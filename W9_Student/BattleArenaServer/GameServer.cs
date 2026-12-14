using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BattleArenaServer
{
    /// <summary>
    /// 협동 미로 탈출 게임 서버
    ///
    /// ═══════════════════════════════════════════════
    ///  3~9주차에 만든 배틀아레나 서버를 미로 탈출용으로 바꾼 것입니다.
    ///
    ///    TCP 7777   닉네임 · 매칭 · 코인 · 사망 · 클리어 · 채팅 · 랭킹   (3 · 4주차)
    ///    UDP 7778   이동 입력 · 위치 동기화                           (5 · 6주차)
    ///    게임 루프  서버 권위 판정 · 속도핵 방어 · AckSeq              (6주차)
    ///    MySQL      접속 기록 · 스테이지 · 판 결과 (트랜잭션 · 저장 큐)  (7 · 8주차)
    ///    Redis      스테이지별 랭킹 (Sorted Set)                      (9주차)
    ///    MongoDB    판 로그 (다시 보기용 문서)
    /// ═══════════════════════════════════════════════
    /// </summary>
    public class GameServer
    {
        public static GameServer Instance { get; private set; } = null!;

        public const int PORT = 7777;

        private Socket? _listenSocket;
        private int _nextPlayerId = 0;

        private GameLoop? _gameLoop;
        private readonly System.Diagnostics.Stopwatch _uptime = new();

        public SaveQueue SaveQueue { get; } = new SaveQueue();

        /// <summary>게임 루프 (세션이 매칭 · 나가기를 맡길 때 씀)</summary>
        public GameLoop Loop => _gameLoop!;

        // 접속 중인 클라이언트 목록 (여러 쓰레드가 동시에 접근 → ConcurrentDictionary)
        private readonly ConcurrentDictionary<int, ClientSession> _sessions = new();

        public GameServer()
        {
            Instance = this;
        }

        // ═══════════════════════════════════════
        // 서버 시작
        // ═══════════════════════════════════════
        public async Task StartAsync()
        {
            PrintBanner();
            _uptime.Start();

            // ── 1. MySQL : 연결 확인 → 지난번 비정상 종료 정리 → 스테이지 읽기 ──
            //   DB 가 없어도 서버는 뜹니다. 게임은 되고 저장만 안 됩니다.
            await Db.CheckAsync();
            await LoadStagesAsync();
            if (Db.IsAvailable) await PlayerRepository.CleanupAfterCrashAsync();
            _ = SaveQueue.RunAsync();

            // ── 2. Redis : 랭킹이 비어 있으면 MySQL 에서 채우기 ──
            if (await RedisCache.ConnectAsync())
                await RankingCache.EnsureFilledAsync("서버 시작");
            RedisCache.Reconnected += () => _ = RankingCache.EnsureFilledAsync("재연결");

            // ── 3. MongoDB : 판 로그 (10주차) ──
            //   MongoDB 가 없어도 서버는 뜹니다. 판 로그만 남지 않습니다.
            if (await MongoStore.ConnectAsync())
                Console.WriteLine($"[Mongo] 판 로그 {await MatchLogRepository.CountAsync()}개");

            // ── 4. TCP 열기 ──
            _listenSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listenSocket.Bind(new IPEndPoint(IPAddress.Any, PORT));
            _listenSocket.Listen(100);
            Console.WriteLine($"[TCP] 포트 {PORT}번에서 접속을 기다립니다...");

            // ── 5. UDP 와 게임 루프 (받는 쪽과 판정하는 쪽을 떼어 놓기 · 6주차) ──
            var udpServer = new UdpServer();
            _ = udpServer.StartAsync();

            _gameLoop = new GameLoop(udpServer);
            _ = _gameLoop.RunAsync();

            _ = StatsLoopAsync();
            _ = ConsoleCommandLoopAsync();

            // ── 6. 접속 받기 무한 반복 ──
            while (true)
            {
                Socket clientSocket = await _listenSocket.AcceptAsync();
                int playerId = Interlocked.Increment(ref _nextPlayerId);

                var session = new ClientSession(clientSocket, playerId);
                _sessions.TryAdd(playerId, session);

                _ = session.RunAsync();       // 기다리지 않고 바로 다음 접속 받으러 감
            }
        }

        /// <summary>
        /// 스테이지 읽기 — DB 의 stages 가 원본, 없으면 코드에 있는 기본 맵
        /// 아이템 점수도 item_types 에서 읽습니다.
        /// </summary>
        private static async Task LoadStagesAsync()
        {
            if (Db.IsAvailable)
            {
                try
                {
                    await StageRepository.LoadItemTypesAsync();
                    List<Stage> stages = await StageRepository.LoadAllAsync();
                    if (stages.Count > 0)
                    {
                        StageCatalog.Replace(stages);
                        Console.WriteLine($"[스테이지] DB 에서 {stages.Count}개를 읽었습니다");
                        return;
                    }
                    Console.WriteLine("[스테이지] DB 의 stages 가 비어 있습니다 — 기본 맵을 씁니다");
                }
                catch (Exception ex)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[스테이지] DB 에서 읽지 못했습니다 — 기본 맵을 씁니다 : {ex.Message}");
                    Console.ResetColor();
                }
            }

            StageCatalog.LoadBuiltIn();
            Console.WriteLine($"[스테이지] 기본 맵 {StageCatalog.Count}개");
        }

        // ═══════════════════════════════════════
        // 상태 출력 — 5초마다
        // ═══════════════════════════════════════
        private async Task StatsLoopAsync()
        {
            while (true)
            {
                await Task.Delay(5000);
                if (_gameLoop == null) continue;

                Console.WriteLine(
                    (GameLoop.DefenseOff ? "[방어OFF] " : "") +
                    $"[통계] t={_uptime.Elapsed.TotalSeconds,5:F0}s | " +
                    $"접속 {_sessions.Count,3} | 방 {_gameLoop.RoomCount,2} | 대기 {_gameLoop.WaitingCount} | " +
                    $"틱 {_gameLoop.Tick,6} | 입력 {_gameLoop.InputCount,6} | " +
                    $"거부 {_gameLoop.RejectCount,4} | 폐기 {_gameLoop.DropCount,4} | " +
                    $"저장 {SaveQueue.Saved} 실패 {SaveQueue.Failed} 대기 {SaveQueue.Pending}");
            }
        }

        // ═══════════════════════════════════════
        // 서버 콘솔 명령
        //
        //   rank N    N번 스테이지 랭킹 TOP 10 (Redis, 없으면 MySQL)
        //   rankdb N  N번 스테이지 랭킹 TOP 10 (MySQL, 비교용)
        //   rebuild   Redis 랭킹을 MySQL 로 다시 채우기
        //   rooms     지금 열린 방
        //   who       지금 접속자
        //   log 닉네임     최근 판 5개 — MongoDB (10주차)
        //   replay 판번호  그 판에 일어난 일 — MongoDB (10주차)
        // ═══════════════════════════════════════
        private async Task ConsoleCommandLoopAsync()
        {
            await Task.Yield();

            while (true)
            {
                string? line = await Task.Run(() => Console.ReadLine());
                if (line == null) return;            // 입력이 없는 환경

                // ── 10주차 : 인자가 있는 명령 (log 홍길동 · replay 7) ──
                string trimmed = line.Trim();
                if (trimmed.StartsWith("log "))
                {
                    await PrintRecentLogsAsync(trimmed.Substring(4).Trim());
                    continue;
                }
                if (trimmed.StartsWith("replay "))
                {
                    if (long.TryParse(trimmed.Substring(7).Trim(), out long id)) await PrintReplayAsync(id);
                    else Console.WriteLine("  사용법 : replay 판번호   (예 : replay 7)");
                    continue;
                }

                string[] words = trimmed.ToLower().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 0) continue;

                int stageId = words.Length > 1 && int.TryParse(words[1], out int n) ? n : 1;

                switch (words[0])
                {
                    case "rank":
                    {
                        var (board, source) = await RankingService.TopBoardAsync(stageId, 10);
                        PrintBoard(stageId, board, source);
                        break;
                    }
                    case "rankdb":
                    {
                        var (board, source) = await RankingService.TopBoardFromDbAsync(stageId, 10);
                        PrintBoard(stageId, board, source);
                        break;
                    }
                    case "rebuild":
                        await RankingCache.RebuildAsync();
                        break;

                    case "rooms":
                        var rooms = Loop.DescribeRooms();
                        if (rooms.Count == 0) Console.WriteLine("  열린 방이 없습니다.");
                        foreach (var r in rooms) Console.WriteLine(r);
                        break;

                    case "who":
                        foreach (var s in GetSessions())
                            Console.WriteLine($"  접속번호 {s.PlayerId,3} · DB id {s.DbPlayerId,4} · {s.Nickname} · " +
                                              (s.Room != null ? $"방 {s.Room.Code}" : s.WaitingStage != 0 ? $"{s.WaitingStage}번 대기" : "로비"));
                        break;

                    default:
                        Console.WriteLine("  명령 : rank N · rankdb N · rebuild · rooms · who · log 닉네임 · replay 판번호");
                        break;
                }
            }
        }

        // ── 10주차 : 판 로그 (MongoDB) ──
        private static async Task PrintRecentLogsAsync(string nickname)
        {
            if (!MongoStore.IsAvailable) { Console.WriteLine("  MongoDB 가 연결되어 있지 않습니다."); return; }
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var logs = await MatchLogRepository.RecentByNicknameAsync(nickname, 5);
                Console.WriteLine($"  ── {nickname} 의 최근 판 {logs.Count}개 (MongoDB · {sw.Elapsed.TotalMilliseconds:0.0}ms) ──");
                foreach (var log in logs)
                {
                    var me = log.Players.Find(p => p.Nickname == nickname);
                    if (me == null) continue;
                    Console.WriteLine($"  판번호 {log.MatchId,4} · {log.EndedAt.ToLocalTime():MM-dd HH:mm} · {log.StageName} · {log.Status} · " +
                                      $"시도 {log.Attempts} · 팀 {log.TeamScore}점 · 내 코인 {me.Coins} · 사망 {me.Deaths} · 사건 {log.Events.Count}개");
                }
                if (logs.Count == 0) Console.WriteLine("  판 기록이 없습니다.");
            }
            catch (Exception ex) { Console.WriteLine($"  읽지 못했습니다 : {ex.GetType().Name}"); }
        }

        private static async Task PrintReplayAsync(long matchId)
        {
            if (!MongoStore.IsAvailable) { Console.WriteLine("  MongoDB 가 연결되어 있지 않습니다."); return; }
            try
            {
                MatchLog? log = await MatchLogRepository.FindByMatchIdAsync(matchId);
                if (log == null) { Console.WriteLine($"  판번호 {matchId} 의 로그가 없습니다."); return; }

                Console.WriteLine($"  ── 판번호 {log.MatchId} · 방 {log.RoomCode} · {log.StageName} · " +
                                  $"{log.StartedAt.ToLocalTime():HH:mm:ss} ~ {log.EndedAt.ToLocalTime():HH:mm:ss} ──");
                foreach (var e in log.Events)
                {
                    string what = e.Type switch
                    {
                        "pickup"  => $"{e.Who} 이(가) {(e.Item == "big_coin" ? "큰 코인" : "코인")} 획득 +{e.Points} ({e.X},{e.Y})",
                        "death"   => $"✗ {e.Who} 사망 — {e.Cause} ({e.X},{e.Y})",
                        "restart" => $"↻ {e.Attempt}번째 시도 시작",
                        "arrive"  => $"{e.Who} 종점 도착 ({e.X},{e.Y})",
                        "clear"   => $"★ 클리어! 팀 {e.Points}점",
                        "abandon" => $"{e.Who} 이탈 — 판 종료",
                        _         => $"{e.Type} {e.Who}",
                    };
                    Console.WriteLine($"  {e.T,5:0.0}s  {what}");
                }
                Console.WriteLine("  결과 : " + string.Join(" · ", log.Players.ConvertAll(p => $"{p.Nickname} 코인 {p.Coins} · 사망 {p.Deaths} · {p.Score}점")));
            }
            catch (Exception ex) { Console.WriteLine($"  읽지 못했습니다 : {ex.GetType().Name}"); }
        }

        private static void PrintBoard(int stageId, string board, string source)
        {
            Stage? st = StageCatalog.Find(stageId);
            Console.WriteLine($"  ── {stageId}번 {st?.Name} 랭킹 ({source}) ──");
            if (board.Length == 0) { Console.WriteLine("  아직 클리어한 팀이 없습니다."); return; }

            foreach (string row in board.Split('|'))
            {
                string[] f = row.Split(',');     // 순위,닉1,닉2,점수,ms,시도
                if (f.Length < 6) continue;
                Console.WriteLine($"  {f[0],2}위  {f[1]} · {f[2]}  {f[3],4}점  {int.Parse(f[4]) / 1000.0,6:0.0}초  {f[5]}번째 시도");
            }
        }

        // ═══════════════════════════════════════
        // 세션 관리
        // ═══════════════════════════════════════
        public void RemoveSession(int playerId) => _sessions.TryRemove(playerId, out _);

        public ClientSession? FindSession(int playerId)
        {
            _sessions.TryGetValue(playerId, out ClientSession? session);
            return session;
        }

        public List<ClientSession> GetSessions() => new List<ClientSession>(_sessions.Values);

        // ═══════════════════════════════════════
        // 닉네임 중복 막기 (접속 중인 사람끼리 · 대소문자 무시)
        //
        //   TryAdd 는 "없으면 넣기" 를 한 번에 합니다.
        //   두 명이 동시에 같은 닉네임을 보내도 한 명만 성공합니다. (8주차 계정 중복 막기와 같은 방법)
        // ═══════════════════════════════════════
        private readonly ConcurrentDictionary<string, int> _nicknames = new(StringComparer.OrdinalIgnoreCase);

        public bool TryClaimNickname(string nickname, int playerId) => _nicknames.TryAdd(nickname, playerId);

        public void ReleaseNickname(string nickname, int playerId)
            => _nicknames.TryRemove(new KeyValuePair<string, int>(nickname, playerId));

        // ═══════════════════════════════════════
        // 시작 화면
        // ═══════════════════════════════════════
        private static void PrintBanner()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("╔════════════════════════════════════╗");
            Console.WriteLine("║      협동 미로 탈출 게임 서버        ║");
            Console.WriteLine("║      7team · TICKET-100             ║");
            Console.WriteLine("╠════════════════════════════════════╣");
            Console.WriteLine("║  TCP 7777 (입장·판정) UDP 7778 (이동)║");
            Console.WriteLine("╚════════════════════════════════════╝");
            Console.ResetColor();

            if (GameLoop.DefenseOff)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine();
                Console.WriteLine("  ★★  방어 OFF 모드 (--nodefense) : 입력 버퍼 상한 · 걸음 쿨타임이 꺼져 있습니다  ★★");
                Console.ResetColor();
            }

            Console.WriteLine();
        }

        // ═══════════════════════════════════════
        // 진입점
        // ═══════════════════════════════════════
        public static async Task Main(string[] args)
        {
            foreach (string a in args)
            {
                if (a == "--nodefense" || a == "-n")
                    GameLoop.DefenseOff = true;
            }

            var server = new GameServer();

            try
            {
                await server.StartAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[서버 에러] {ex.Message}");
                Console.WriteLine("아무 키나 누르면 종료합니다.");
                Console.ReadKey();
            }
        }
    }
}
