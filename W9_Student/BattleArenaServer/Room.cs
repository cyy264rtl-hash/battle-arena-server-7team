using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace BattleArenaServer
{
    /// <summary>방 안의 플레이어 한 명 (이번 판 기록)</summary>
    public class RoomPlayer
    {
        public ClientSession Session = null!;
        public int  X;
        public int  Y;
        public bool Arrived;      // 종점에 도착해서 상대를 기다리는 중
        public int  Coins;        // 이번 시도에서 먹은 코인 수
        public int  Score;        // 이번 시도에서 얻은 점수 (사망하면 0)
        public int  Deaths;       // 이번 판 전체 사망 횟수

        public int Id => Session.PlayerId;
    }

    /// <summary>움직이는 장애물 하나 (벽에 닿으면 방향을 뒤집어 왕복)</summary>
    public class Mover
    {
        public int X, Y, Dx, Dy;
    }

    public enum TickResult { None, Died, Cleared }

    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  방 하나 = 두 명이 하는 판 하나
    ///
    ///  6주차 GameLoop 에 있던 "판정" 을 방 단위로 옮긴 것입니다.
    ///  배틀아레나는 서버 전체가 한 판이었는데, 미로 탈출은 두 명씩 따로 놀아서
    ///  방마다 맵 · 코인 · 장애물 · 시도 횟수를 따로 가집니다.
    ///
    ///  ★ 이 클래스의 함수는 전부 GameLoop 틱 안에서만 불립니다
    ///    그래서 6주차처럼 lock 이 없습니다.
    ///    "두 명이 같은 코인에 동시에 들어오면?" 도 먼저 처리한 사람이 가져갑니다.
    ///
    ///  ── 한 틱의 판정 순서 (README 3장) ──
    ///
    ///      벽 확인  →  장애물(사망)  →  코인  →  종점
    ///
    ///    사망과 종점 도착이 같은 틱에 겹치면 사망이 이깁니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public class Room
    {
        /// <summary>움직이는 장애물이 한 칸 가는 데 걸리는 틱 (8틱 ≒ 0.26초, 플레이어의 절반 속도)</summary>
        public const int MOVER_TICKS = 8;

        public readonly int    Id;
        public readonly string Code;
        public readonly Stage  Stage;
        public readonly RoomPlayer[] Players;     // 만들 때 정해지고 안 바뀝니다 (채팅이 다른 쓰레드에서 읽음)

        public int      Attempt   { get; private set; }
        public DateTime StartedAt { get; private set; }
        public bool     Finished  { get; private set; }

        /// <summary>DB 의 matches.id 를 받아 둘 곳 (저장 큐가 채움)</summary>
        public readonly MatchHandle Handle = new MatchHandle();

        private readonly List<(int X, int Y, int TypeId)> _coins = new();
        private readonly List<Mover> _movers = new();
        private readonly Random _rng;

        // DB · MongoDB 로 보낼 기록
        private readonly List<PickupRow> _pickups = new();
        private readonly List<RoundEvent> _events = new();

        public int TeamScore
        {
            get { int sum = 0; foreach (var p in Players) sum += p.Score; return sum; }
        }

        public Room(int id, string code, Stage stage, ClientSession a, ClientSession b, Random rng)
        {
            Id      = id;
            Code    = code;
            Stage   = stage;
            _rng    = rng;
            Players = new[]
            {
                new RoomPlayer { Session = a },
                new RoomPlayer { Session = b },
            };
        }

        public RoomPlayer? Find(int playerId)
        {
            foreach (var p in Players) if (p.Id == playerId) return p;
            return null;
        }

        private long ElapsedMs => (long)(DateTime.Now - StartedAt).TotalMilliseconds;

        // ═══════════════════════════════════════
        // 시작 · 재시작
        // ═══════════════════════════════════════
        public void Start()
        {
            StartedAt = DateTime.Now;
            Attempt   = 1;
            ResetAttempt();

            SendToAll(new GameStartPacket
            {
                RoomCode  = Code,
                StageId   = Stage.Id,
                StageName = Stage.Name,
                Width     = Stage.Width,
                Height    = Stage.Height,
                Map       = Stage.ClientMap(),
                Players   = DescribePlayers(),
                Coins     = DescribeCoins(),
                Movers    = DescribeMovers(),
                Attempt   = Attempt,
            });
        }

        /// <summary>
        /// 새 시도 준비 — 출발점 다시 뽑기 · 코인 다시 배치 · 장애물 처음 위치로
        ///
        /// 클리어 시간은 여기서 리셋하지 않습니다. 판 시작부터 계속 셉니다.
        /// </summary>
        private void ResetAttempt()
        {
            // 출발점 후보 중 서로 다른 두 칸
            var spawns = new List<(int X, int Y)>(Stage.Spawns);
            for (int i = spawns.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (spawns[i], spawns[j]) = (spawns[j], spawns[i]);
            }

            for (int i = 0; i < Players.Length; i++)
            {
                Players[i].X       = spawns[i].X;
                Players[i].Y       = spawns[i].Y;
                Players[i].Arrived = false;
                Players[i].Coins   = 0;
                Players[i].Score   = 0;
            }

            _coins.Clear();
            _coins.AddRange(Stage.Coins);

            _movers.Clear();
            foreach (var m in Stage.Movers)
                _movers.Add(new Mover { X = m.X, Y = m.Y, Dx = m.Dx, Dy = m.Dy });
        }

        // ═══════════════════════════════════════
        // 이동 — GameLoop 가 걸음 쿨타임 · 입력 줄을 확인한 뒤 부릅니다
        //
        //   벽이나 맵 밖이면 제자리. 판정은 Tick 에서 한꺼번에 합니다.
        // ═══════════════════════════════════════
        public void MovePlayer(RoomPlayer p, int dx, int dy)
        {
            if (p.Arrived) return;                  // 종점에 도착한 사람은 입력 무시 (README 3장)

            int nx = p.X + dx;
            int ny = p.Y + dy;
            if (Stage.IsWall(nx, ny)) return;      // ① 벽

            p.X = nx;
            p.Y = ny;
        }

        // ═══════════════════════════════════════
        // 판정 — 틱마다 한 번
        // ═══════════════════════════════════════
        public TickResult Tick(long tick, Dictionary<int, (int X, int Y)> before)
        {
            if (Finished) return TickResult.None;

            // 움직이는 장애물
            var moverBefore = new List<(int X, int Y)>(_movers.Count);
            foreach (var m in _movers) moverBefore.Add((m.X, m.Y));
            if (tick % MOVER_TICKS == 0) MoveMovers();

            // ② 장애물 — 한 명이라도 닿으면 둘 다 재시작
            var dead = new List<(RoomPlayer P, string Why)>();
            foreach (var p in Players)
            {
                string? why = HitsObstacle(p, before, moverBefore);
                if (why != null) dead.Add((p, why));
            }

            if (dead.Count > 0)
            {
                Restart(dead);
                return TickResult.Died;
            }

            // ③ 코인 — 배열 순서대로 처리하니 먼저 처리된 사람이 가져갑니다
            foreach (var p in Players)
            {
                int idx = _coins.FindIndex(c => c.X == p.X && c.Y == p.Y);
                if (idx < 0) continue;

                var coin   = _coins[idx];
                int points = ItemTypes.PointsOf(coin.TypeId);
                _coins.RemoveAt(idx);

                p.Coins++;
                p.Score += points;

                _pickups.Add(new PickupRow
                {
                    PlayerDbId = p.Session.DbPlayerId,
                    ItemTypeId = coin.TypeId,
                    AttemptNo  = Attempt,
                    X          = coin.X,
                    Y          = coin.Y,
                    PickedAt   = DateTime.Now,
                });
                Log(new RoundEvent { Type = "pickup", Who = p.Session.Nickname,
                                     Item = coin.TypeId == ItemTypes.BIG_COIN ? "big_coin" : "coin",
                                     Points = points, X = coin.X, Y = coin.Y });

                SendToAll(new CoinPickedPacket
                {
                    PlayerId  = p.Id,
                    X         = coin.X,
                    Y         = coin.Y,
                    Points    = points,
                    TeamScore = TeamScore,
                });
            }

            // ④ 종점
            foreach (var p in Players)
            {
                if (p.Arrived || !Stage.Goals[p.X, p.Y]) continue;

                p.Arrived = true;
                Log(new RoundEvent { Type = "arrive", Who = p.Session.Nickname, X = p.X, Y = p.Y });
                SendToAll(new PlayerArrivedPacket { PlayerId = p.Id });
            }

            if (Array.TrueForAll(Players, p => p.Arrived))
            {
                Clear();
                return TickResult.Cleared;
            }

            return TickResult.None;
        }

        private void MoveMovers()
        {
            foreach (var m in _movers)
            {
                int nx = m.X + m.Dx, ny = m.Y + m.Dy;
                if (!MoverCanEnter(nx, ny))
                {
                    m.Dx = -m.Dx;                    // 막히면 뒤로 돌아서
                    m.Dy = -m.Dy;
                    nx = m.X + m.Dx;
                    ny = m.Y + m.Dy;
                    if (!MoverCanEnter(nx, ny)) continue;   // 양쪽 다 막혔으면 제자리
                }
                m.X = nx;
                m.Y = ny;
            }
        }

        /// <summary>움직이는 장애물은 벽 · 고정 장애물 · 종점에서 돌아섭니다 (종점에서 기다리는 사람을 치지 않게)</summary>
        private bool MoverCanEnter(int x, int y)
            => !Stage.IsWall(x, y) && !Stage.Obstacles[x, y] && !Stage.Goals[x, y];

        /// <summary>부딪혔으면 이유, 아니면 null</summary>
        private string? HitsObstacle(RoomPlayer p, Dictionary<int, (int X, int Y)> before,
                                     List<(int X, int Y)> moverBefore)
        {
            if (Stage.Obstacles[p.X, p.Y]) return "장애물";

            (int X, int Y) prev = before.TryGetValue(p.Id, out var b) ? b : (p.X, p.Y);

            for (int i = 0; i < _movers.Count; i++)
            {
                var m = _movers[i];
                if (m.X == p.X && m.Y == p.Y) return "움직이는 장애물";

                // 서로 자리를 바꾼 경우 (한 틱 안에 스쳐 지나감) 도 부딪힌 것
                var mb = moverBefore[i];
                if (mb.X == p.X && mb.Y == p.Y && m.X == prev.X && m.Y == prev.Y) return "움직이는 장애물(엇갈림)";
            }
            return null;
        }

        private void Restart(List<(RoomPlayer P, string Why)> dead)
        {
            var ids = new List<string>();
            var why = new List<string>();
            foreach (var (p, reason) in dead)
            {
                p.Deaths++;                          // 동시 사망이면 둘 다 +1
                ids.Add(p.Id.ToString());
                why.Add($"{p.Session.Nickname} ({p.X},{p.Y}) {reason}");
                Log(new RoundEvent { Type = "death", Who = p.Session.Nickname, X = p.X, Y = p.Y,
                                     Attempt = Attempt, Cause = reason });
            }

            Attempt++;                               // 동시 사망이어도 시도는 +1
            ResetAttempt();
            Log(new RoundEvent { Type = "restart", Attempt = Attempt });

            Console.WriteLine($"[방 {Code}] 사망 {string.Join(" · ", why)} → {Attempt}번째 시도");

            SendToAll(new PlayerDiedPacket
            {
                DeadIds = string.Join(",", ids),
                Attempt = Attempt,
                Players = DescribePlayers(),
                Coins   = DescribeCoins(),
            });
        }

        // ═══════════════════════════════════════
        // 끝 — 클리어 / 이탈
        //
        //   결과는 저장 큐에 넣기만 합니다 (8주차 TODO 7 과 같은 이유).
        //   순위는 저장이 끝나야 알 수 있어서 저장 큐가 CLEAR_RANK 로 따로 보냅니다.
        // ═══════════════════════════════════════
        private void Clear()
        {
            Finished = true;
            int clearMs = (int)ElapsedMs;
            Log(new RoundEvent { Type = "clear", Attempt = Attempt, Points = TeamScore });

            var board = new StringBuilder();
            foreach (var p in Players)
            {
                if (board.Length > 0) board.Append('|');
                board.Append($"{p.Id},{p.Session.Nickname},{p.Coins},{p.Score},{p.Deaths}");
            }

            Console.WriteLine($"[방 {Code}] 클리어 — {Stage.Name} · 팀 {TeamScore}점 · {clearMs / 1000.0:0.0}초 · {Attempt}번째 시도");

            SendToAll(new StageClearPacket
            {
                StageId     = Stage.Id,
                TeamScore   = TeamScore,
                ClearTimeMs = clearMs,
                Attempts    = Attempt,
                Board       = board.ToString(),
            });

            GameServer.Instance.SaveQueue.Enqueue(BuildRecord("CLEAR", clearMs));
        }

        /// <summary>한 명이 나감 — 판을 ABANDON 으로 끝내고 남은 사람에게 알림</summary>
        public void Abandon(int leaverId)
        {
            if (Finished) return;
            Finished = true;

            Log(new RoundEvent { Type = "abandon", Who = Find(leaverId)?.Session.Nickname, Attempt = Attempt });
            Console.WriteLine($"[방 {Code}] 이탈 (접속번호 {leaverId}) → 판 종료");

            foreach (var p in Players)
            {
                if (p.Id == leaverId) continue;
                _ = p.Session.SendAsync(new PartnerLeftPacket
                {
                    Message = "상대가 나가서 판이 끝났습니다. 로비로 돌아갑니다.",
                });
            }

            GameServer.Instance.SaveQueue.Enqueue(BuildRecord("ABANDON", null));
        }

        private MatchRecord BuildRecord(string status, int? clearMs)
        {
            var record = new MatchRecord
            {
                Handle      = Handle,
                StageId     = Stage.Id,
                StageName   = Stage.Name,
                RoomCode    = Code,
                Status      = status,
                Attempts    = Attempt,
                StartedAt   = StartedAt,
                EndedAt     = DateTime.Now,
                ClearTimeMs = clearMs,
                TeamScore   = status == "CLEAR" ? TeamScore : 0,
                Pickups     = _pickups,
                Events      = _events,
            };

            foreach (var p in Players)
            {
                record.Entries.Add(new MatchEntry
                {
                    PlayerId   = p.Session.DbPlayerId,
                    SessionId  = p.Id,
                    Nickname   = p.Session.Nickname,
                    Coins      = p.Coins,
                    Deaths     = p.Deaths,
                    Score      = status == "CLEAR" ? p.Score : 0,
                });
            }
            return record;
        }

        // ═══════════════════════════════════════
        // 알리기
        // ═══════════════════════════════════════
        public void SendToAll(object packet)
        {
            foreach (var p in Players) _ = p.Session.SendAsync(packet);
        }

        /// <summary>
        /// STATE · MOVERS 를 방 사람에게 (UDP)
        ///
        ///   STATE|tick|ackSeq|id,x,y,도착|id,x,y,도착
        ///
        /// 6주차처럼 본문은 한 번만 만들고 ackSeq 만 사람마다 바꿔 붙입니다.
        /// </summary>
        public async Task BroadcastStateAsync(UdpServer udp, long tick)
        {
            var body = new StringBuilder();
            foreach (var p in Players)
                body.Append($"|{p.Id},{p.X},{p.Y},{(p.Arrived ? 1 : 0)}");

            string bodyMsg   = body.ToString();
            string moversMsg = _movers.Count > 0 ? UdpPacket.MOVERS + "|" + DescribeMovers() : "";

            foreach (var p in Players)
            {
                var ep = p.Session.UdpEndPoint;
                if (ep == null) continue;

                await udp.SendToAsync(ep, $"{UdpPacket.STATE}|{tick}|{p.Session.AckSeq}{bodyMsg}");
                if (moversMsg.Length > 0) await udp.SendToAsync(ep, moversMsg);
            }
        }

        private string DescribePlayers()
        {
            var parts = new List<string>();
            foreach (var p in Players) parts.Add($"{p.Id},{p.Session.Nickname},{p.X},{p.Y}");
            return string.Join("|", parts);
        }

        private string DescribeCoins()
        {
            var parts = new List<string>();
            foreach (var c in _coins) parts.Add($"{c.X},{c.Y},{c.TypeId}");
            return string.Join("|", parts);
        }

        private string DescribeMovers()
        {
            var parts = new List<string>();
            foreach (var m in _movers) parts.Add($"{m.X},{m.Y}");
            return string.Join("|", parts);
        }

        /// <summary>
        /// [10주차] 판 로그에 사건 하나 (판이 끝나면 MongoDB 에 문서 하나로 저장)
        ///
        /// W10 처럼 "의미 있는 사건" 만 남깁니다. 이동 한 칸 한 칸은 너무 많아서 넣지 않습니다.
        /// </summary>
        private void Log(RoundEvent e)
        {
            e.T = Math.Round((DateTime.Now - StartedAt).TotalSeconds, 1);
            _events.Add(e);
        }
    }
}
