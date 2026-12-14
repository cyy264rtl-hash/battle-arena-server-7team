using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace BattleArenaServer
{
    /// <summary>
    /// 클라이언트 한 명과의 연결을 담당
    ///
    /// 클라이언트가 접속할 때마다 이 객체가 하나씩 만들어집니다.
    /// TCP 로 받는 것(닉네임 · 매칭 · 채팅 · 랭킹)은 여기서,
    /// UDP 로 받는 이동은 GameLoop 가 처리합니다.
    /// </summary>
    public class ClientSession
    {
        public int    PlayerId { get; private set; }
        public string Nickname { get; private set; } = "";
        public bool   HasNickname => Nickname.Length > 0;

        /// <summary>TCP 로 접속한 IP (UDP 주소를 등록할 때 같은 IP 인지 확인)</summary>
        public IPAddress? RemoteIp { get; }

        /// <summary>이 플레이어의 UDP 주소 (HELLO 를 받으면 채워짐)</summary>
        public EndPoint? UdpEndPoint { get; set; }

        /// <summary>받아본 중 가장 큰 시퀀스 번호 (중복 · 역순 패킷 거르기)</summary>
        public int LastSeq { get; set; }

        /// <summary>걸음에 써먹은 시퀀스 번호 (STATE 로 돌려주는 영수증 · 6주차)</summary>
        public int AckSeq { get; set; }

        /// <summary>다음 걸음이 가능해지는 틱 (속도핵 방어 · 6주차)</summary>
        public long NextStepTick { get; set; }

        /// <summary>DB 의 players.id (DB 없이 들어오면 0 → 결과가 저장되지 않음)</summary>
        public int DbPlayerId { get; private set; }

        // ── 아래 둘은 GameLoop 틱 안에서만 바꿉니다 ──

        /// <summary>지금 들어가 있는 방 (없으면 로비)</summary>
        public Room? Room { get; set; }

        /// <summary>매칭을 기다리는 스테이지 (0 이면 안 기다림)</summary>
        public int WaitingStage { get; set; }

        /// <summary>닉네임 2~12자 (README 4장)</summary>
        public const int MIN_NICKNAME = 2;
        public const int MAX_NICKNAME = 12;

        private readonly Socket _socket;
        private bool _isConnected = true;
        public bool IsConnected => _isConnected;

        public ClientSession(Socket socket, int playerId)
        {
            _socket  = socket;
            PlayerId = playerId;
            RemoteIp = (socket.RemoteEndPoint as IPEndPoint)?.Address;
        }

        public bool SameIp(EndPoint udpFrom)
        {
            if (RemoteIp == null || udpFrom is not IPEndPoint ep) return false;
            return Normalize(ep.Address).Equals(Normalize(RemoteIp));
        }

        private static IPAddress Normalize(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

        // ═══════════════════════════════════════
        // 수신 루프
        // ═══════════════════════════════════════
        public async Task RunAsync()
        {
            Console.WriteLine($"[접속] ID:{PlayerId}  {_socket.RemoteEndPoint}");

            try
            {
                while (_isConnected)
                {
                    string? json = await PacketHelper.ReceiveAsync(_socket);
                    if (json == null) break;               // 연결이 끊김

                    await HandlePacketAsync(json);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[에러] ID:{PlayerId}  {ex.Message}");
            }
            finally
            {
                Disconnect();
            }
        }

        // ═══════════════════════════════════════
        // 패킷 처리
        //
        //   형식이 깨진 패킷은 그 패킷만 버리고 연결은 유지합니다 (README 8장).
        //   닉네임을 정하기 전에는 닉네임 요청만 받습니다.
        // ═══════════════════════════════════════
        private async Task HandlePacketAsync(string json)
        {
            // JSON 에서 Type 만 먼저 꺼내기 (3주차와 같은 방법)
            int type;
            try
            {
                dynamic? packet = JsonConvert.DeserializeObject(json);
                if (packet == null) return;
                type = (int)packet.Type;
            }
            catch (Exception)
            {
                Console.WriteLine($"[경고] ID:{PlayerId} 형식이 깨진 패킷을 버립니다 : {Shorten(json)}");
                return;
            }

            if (!HasNickname && type != PacketType.NICKNAME_REQ)
            {
                await SendAsync(new NoticePacket { Message = "닉네임을 먼저 정해 주세요." });
                return;
            }

            // 종류를 알았으면 그 종류의 클래스로 다시 읽습니다
            try
            {
                switch (type)
                {
                    case PacketType.NICKNAME_REQ:
                        var nick = JsonConvert.DeserializeObject<NicknameReqPacket>(json);
                        await HandleNicknameAsync(nick?.Nickname ?? "");
                        break;

                    case PacketType.CHAT:
                        var chat = JsonConvert.DeserializeObject<ChatPacket>(json);
                        HandleChat(chat?.Message ?? "");
                        break;

                    case PacketType.MATCH_REQ:
                        var match = JsonConvert.DeserializeObject<MatchReqPacket>(json);
                        GameServer.Instance.Loop.Post(new LoopCommand
                        {
                            Kind    = LoopCommandKind.MatchRequest,
                            Session = this,
                            StageId = match?.StageId ?? 0,
                        });
                        break;

                    case PacketType.MATCH_CANCEL:
                        GameServer.Instance.Loop.Post(new LoopCommand { Kind = LoopCommandKind.Cancel, Session = this });
                        break;

                    case PacketType.RANKING_REQ:
                        var rank = JsonConvert.DeserializeObject<RankingReqPacket>(json);
                        await HandleRankingAsync(rank?.StageId ?? 0);
                        break;

                    default:
                        Console.WriteLine($"[경고] ID:{PlayerId} 모르는 패킷 타입 {type}");
                        break;
                }
            }
            catch (JsonException)
            {
                Console.WriteLine($"[경고] ID:{PlayerId} 형식이 깨진 패킷을 버립니다 : {Shorten(json)}");
            }
        }

        /// <summary>
        /// 닉네임 정하기
        ///
        ///   1. 2~12자 · 한글 · 영문 · 숫자 · _ 만     → 아니면 INVALID
        ///   2. 지금 접속 중인 사람과 겹치면              → DUPLICATE
        ///   3. DB 의 players 에 접속 기록 한 줄          (DB 가 없으면 건너뜀)
        ///
        /// 여기서 DB 를 await 해도 됩니다. 이 사람 전용 수신 루프라서
        /// 기다리는 동안 멈추는 건 이 사람 하나뿐이고 게임 루프는 계속 돕니다.
        /// </summary>
        private async Task HandleNicknameAsync(string requested)
        {
            if (HasNickname) return;                      // 한 접속에 한 번만

            string nick = requested.Trim();
            if (!IsValidNickname(nick))
            {
                await SendAsync(new NicknameFailPacket { Reason = "INVALID" });
                return;
            }

            if (!GameServer.Instance.TryClaimNickname(nick, PlayerId))
            {
                await SendAsync(new NicknameFailPacket { Reason = "DUPLICATE" });
                return;
            }

            Nickname = nick;
            string greeting = $"{Nickname}님, 환영합니다.";

            if (Db.IsAvailable)
            {
                try
                {
                    DbPlayerId = await PlayerRepository.JoinAsync(Nickname, RemoteIp?.ToString() ?? "");
                }
                catch (Exception ex)
                {
                    // DB 가 죽어 있어도 게임은 됩니다. 저장만 안 됩니다.
                    Console.WriteLine($"[DB] 접속 기록 실패 — 저장 없이 입장 : {ex.Message}");
                    greeting += " (DB 연결 실패 — 이번 접속의 기록은 저장되지 않습니다)";
                }
            }
            else
            {
                greeting += " (DB 없이 실행 중 — 기록은 저장되지 않습니다)";
            }

            // ── 10주차 : 지난 판 기록 붙이기 (MongoDB) ──
            greeting += await LastMatchTextAsync(Nickname);

            Console.WriteLine($"[입장] {Nickname} (접속번호 {PlayerId} · DB id {DbPlayerId})");

            await SendAsync(new NicknameOkPacket
            {
                PlayerId = PlayerId,
                Nickname = Nickname,
                Message  = greeting,
                Stages   = StageCatalog.Describe(),
            });
        }

        /// <summary>
        /// [10주차 TODO 6] 인사말 뒤에 붙일 지난 판 기록 — " · 지난 판 : 움직이는 벽 클리어 (팀 90점 · 3번째 시도)"
        ///
        /// MongoDB 가 없거나, 판 기록이 없거나, 실패하면 빈 문자열. (인사 하나 때문에 입장이 실패하면 안 됨)
        /// </summary>
        private static async Task<string> LastMatchTextAsync(string nickname)
        {
            if (!MongoStore.IsAvailable) return "";

            try
            {
                var recent = await MatchLogRepository.RecentByNicknameAsync(nickname, 1);
                if (recent.Count == 0) return "";

                MatchLog last = recent[0];
                return last.Status == "CLEAR"
                    ? $" · 지난 판 : {last.StageName} 클리어 (팀 {last.TeamScore}점 · {last.Attempts}번째 시도)"
                    : $" · 지난 판 : {last.StageName} 중단";
            }
            catch (Exception)
            {
                return "";
            }
        }

        public static bool IsValidNickname(string nick)
        {
            if (nick.Length < MIN_NICKNAME || nick.Length > MAX_NICKNAME) return false;
            foreach (char c in nick)
            {
                bool ok = char.IsLetterOrDigit(c) || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>채팅은 같은 방 사람에게만 (방이 없으면 무시)</summary>
        private void HandleChat(string message)
        {
            message = message.Trim();
            if (message.Length == 0) return;
            if (message.Length > 100) message = message.Substring(0, 100);

            Room? room = Room;
            if (room == null) return;

            room.SendToAll(new ChatEchoPacket { Nickname = Nickname, Message = message });
        }

        /// <summary>랭킹 TOP 10 — Redis 먼저, 안 되면 MySQL (9주차와 같은 순서)</summary>
        private async Task HandleRankingAsync(int stageId)
        {
            var (board, source) = await RankingService.TopBoardAsync(stageId, 10);
            await SendAsync(new RankingPacket { StageId = stageId, Board = board, Source = source });
        }

        private static string Shorten(string s) => s.Length <= 80 ? s : s.Substring(0, 80) + "...";

        // ═══════════════════════════════════════
        // 전송
        // ═══════════════════════════════════════
        public async Task SendAsync(object packet)
        {
            if (!_isConnected) return;

            try
            {
                // PacketHelper 가 [길이][본문] 을 배열 하나로 붙여서 한 번에 보냅니다 (3주차)
                await PacketHelper.SendAsync(_socket, packet);
            }
            catch
            {
                Disconnect();
            }
        }

        // ═══════════════════════════════════════
        // 연결 종료
        // ═══════════════════════════════════════
        public void Disconnect()
        {
            if (!_isConnected) return;
            _isConnected = false;

            Console.WriteLine($"[퇴장] {(HasNickname ? Nickname : "(닉네임 없음)")} (ID:{PlayerId})");

            try
            {
                _socket.Shutdown(SocketShutdown.Both);
                _socket.Close();
            }
            catch { }

            GameServer.Instance.RemoveSession(PlayerId);
            if (HasNickname) GameServer.Instance.ReleaseNickname(Nickname, PlayerId);

            // 방 · 매칭 정리는 게임 루프에게 맡깁니다 (상대에게 PARTNER_LEFT · ABANDON 저장)
            GameServer.Instance.Loop.Post(new LoopCommand { Kind = LoopCommandKind.Disconnect, Session = this });

            // players.left_at 기록 (기다리지 않음)
            if (DbPlayerId != 0) _ = PlayerRepository.LeaveSafeAsync(DbPlayerId);
        }
    }
}
