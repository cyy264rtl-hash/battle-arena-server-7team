using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TestClient
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  미로 탈출 테스트 봇 (콘솔)
    ///
    ///  Unity 없이 서버를 확인할 때 씁니다. 창 두 개에서 띄우면 둘이 매칭되어
    ///  알아서 코인을 줍고 종점까지 갑니다.
    ///
    ///    TestClient.exe 봇1 1          ← 닉네임 봇1, 1번 스테이지
    ///    TestClient.exe 봇2 1
    ///
    ///  옵션
    ///    --games N    N판 하고 끝내기 (기본 1)
    ///    --speedhack  MOVE 를 10배 빨리 보내기 (서버 걸음 쿨타임 확인용)
    ///
    ///  봇이 하는 일은 실제 클라와 같습니다. 방향(W A S D)만 보내고
    ///  위치는 서버가 STATE 로 알려 준 값을 따릅니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class Program
    {
        private const string SERVER_IP = "127.0.0.1";
        private const int    TCP_PORT  = 7777;
        private const int    UDP_PORT  = 7778;
        private const int    MOVE_MS   = 140;    // 서버 걸음 쿨타임(132ms)보다 조금 느리게

        private static readonly object _lock = new object();

        private static Socket   _tcp = null!;
        private static Socket   _udp = null!;
        private static EndPoint _udpServer = null!;

        // ── 게임 상태 (TCP · UDP 수신 쓰레드가 바꾸고 이동 루프가 읽음 → _lock) ──
        private static int      _myId;
        private static string   _nick = "봇";
        private static int      _stageId = 1;
        private static bool     _inGame;
        private static bool     _gotState;
        private static string[] _map = new string[0];
        private static readonly Dictionary<(int, int), int> _coins = new();
        private static readonly List<(int X, int Y)> _movers = new();
        private static (int X, int Y) _me;
        private static bool     _arrived;
        private static int      _seq;

        private static long _lastStatus;
        private static int  _gamesLeft = 1;
        private static bool _speedHack;
        private static readonly ManualResetEventSlim _done = new(false);

        public static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            var plain = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--games" && i + 1 < args.Length) _gamesLeft = int.Parse(args[++i]);
                else if (args[i] == "--speedhack") _speedHack = true;
                else plain.Add(args[i]);
            }
            if (plain.Count > 0) _nick = plain[0];
            if (plain.Count > 1) _stageId = int.Parse(plain[1]);

            _tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await _tcp.ConnectAsync(SERVER_IP, TCP_PORT);

            _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udp.Bind(new IPEndPoint(IPAddress.Any, 0));
            _udpServer = new IPEndPoint(IPAddress.Parse(SERVER_IP), UDP_PORT);

            Log($"접속 {SERVER_IP}:{TCP_PORT}");

            _ = TcpLoopAsync();
            _ = UdpLoopAsync();
            _ = MoveLoopAsync();

            await SendAsync(new { Type = 1, Nickname = _nick });

            // 시간 제한 3분 (봇이 막혀서 영영 못 끝내는 경우)
            if (!_done.Wait(TimeSpan.FromMinutes(3)))
                Log("3분 안에 끝나지 않았습니다 — 종료");

            _tcp.Close();
        }

        // ═══════════════════════════════════════
        // TCP 받기
        // ═══════════════════════════════════════
        private static async Task TcpLoopAsync()
        {
            try
            {
                while (true)
                {
                    byte[]? head = await ReceiveExactAsync(4);
                    if (head == null) break;
                    byte[]? body = await ReceiveExactAsync(BitConverter.ToInt32(head, 0));
                    if (body == null) break;

                    Handle(JObject.Parse(Encoding.UTF8.GetString(body)));
                }
            }
            catch (Exception ex)
            {
                Log($"TCP 에러 : {ex.Message}");
            }
            Log("서버 연결 끊김");
            _done.Set();
        }

        private static void Handle(JObject p)
        {
            int type = p.Value<int>("Type");
            switch (type)
            {
                case 2:   // NICKNAME_OK
                    _myId = p.Value<int>("PlayerId");
                    Log($"입장 — 접속번호 {_myId} · {p["Message"]} · 스테이지 [{p["Stages"]}]");
                    _ = SendAsync(new { Type = 10, StageId = _stageId });
                    break;

                case 3:   // NICKNAME_FAIL
                    Log($"닉네임 거절 : {p["Reason"]}");
                    _done.Set();
                    break;

                case 11:  // MATCH_WAIT
                    Log($"{p["Message"]}");
                    break;

                case 20:  // GAME_START
                    lock (_lock)
                    {
                        _map = p["Map"]!.ToObject<string[]>()!;
                        ReadPlayers(p.Value<string>("Players")!);
                        ReadCoins(p.Value<string>("Coins")!);
                        ReadMovers(p.Value<string>("Movers")!);
                        _arrived  = false;
                        _gotState = false;
                        _inGame   = true;
                    }
                    Log($"게임 시작 — 방 {p["RoomCode"]} · {p["StageName"]} · 내 위치 {_me} · 코인 {_coins.Count}개");
                    _ = HelloUntilStateAsync();
                    break;

                case 21:  // COIN_PICKED
                    lock (_lock) _coins.Remove((p.Value<int>("X"), p.Value<int>("Y")));
                    Log($"코인 — 접속번호 {p["PlayerId"]} +{p["Points"]} (팀 {p["TeamScore"]}점)");
                    break;

                case 22:  // PLAYER_DIED
                    lock (_lock)
                    {
                        ReadPlayers(p.Value<string>("Players")!);
                        ReadCoins(p.Value<string>("Coins")!);
                        _arrived = false;
                    }
                    Log($"사망 [{p["DeadIds"]}] → {p["Attempt"]}번째 시도, 새 위치 {_me}");
                    break;

                case 23:  // PLAYER_ARRIVED
                    if (p.Value<int>("PlayerId") == _myId) lock (_lock) _arrived = true;
                    Log($"종점 도착 — 접속번호 {p["PlayerId"]}");
                    break;

                case 24:  // STAGE_CLEAR
                    lock (_lock) _inGame = false;
                    Log($"클리어! 팀 {p["TeamScore"]}점 · {p.Value<int>("ClearTimeMs") / 1000.0:0.0}초 · " +
                        $"{p["Attempts"]}번째 시도 · [{p["Board"]}]");
                    break;

                case 26:  // CLEAR_RANK
                    Log(p.Value<int>("Rank") > 0
                        ? $"순위 {p["Rank"]}위 / {p["Total"]}팀"
                        : "순위 없음 (DB · Redis 없이 실행 중)");
                    NextGame();
                    break;

                case 25:  // PARTNER_LEFT
                    lock (_lock) _inGame = false;
                    Log($"{p["Message"]}");
                    _done.Set();
                    break;

                case 31:  // RANKING
                    Log($"{p["StageId"]}번 랭킹 ({p["Source"]})");
                    foreach (string row in (p.Value<string>("Board") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
                        Log($"   {row}");
                    _done.Set();
                    break;

                case 6:   // CHAT_ECHO
                    Log($"[채팅] {p["Nickname"]} : {p["Message"]}");
                    break;

                case 40:  // NOTICE
                    Log($"[공지] {p["Message"]}");
                    break;
            }
        }

        private static void NextGame()
        {
            _gamesLeft--;
            if (_gamesLeft > 0) _ = SendAsync(new { Type = 10, StageId = _stageId });
            else                _ = SendAsync(new { Type = 30, StageId = _stageId });   // 끝나기 전에 랭킹 한 번
        }

        private static void ReadPlayers(string s)
        {
            foreach (string part in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = part.Split(',');        // id,닉,x,y
                if (int.Parse(f[0]) == _myId) _me = (int.Parse(f[2]), int.Parse(f[3]));
            }
        }

        private static void ReadCoins(string s)
        {
            _coins.Clear();
            foreach (string part in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = part.Split(',');
                _coins[(int.Parse(f[0]), int.Parse(f[1]))] = int.Parse(f[2]);
            }
        }

        private static void ReadMovers(string s)
        {
            _movers.Clear();
            foreach (string part in s.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = part.Split(',');
                _movers.Add((int.Parse(f[0]), int.Parse(f[1])));
            }
        }

        // ═══════════════════════════════════════
        // UDP — HELLO 는 STATE 가 올 때까지 반복 (UDP 라 잃어버릴 수 있음)
        // ═══════════════════════════════════════
        private static async Task HelloUntilStateAsync()
        {
            for (int i = 0; i < 20; i++)
            {
                lock (_lock) if (_gotState || !_inGame) return;
                await SendUdpAsync($"HELLO|{_myId}");
                await Task.Delay(200);
            }
        }

        private static async Task UdpLoopAsync()
        {
            var buf = new byte[2048];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                try
                {
                    var r = await _udp.ReceiveFromAsync(new ArraySegment<byte>(buf), SocketFlags.None, any);
                    string[] parts = Encoding.UTF8.GetString(buf, 0, r.ReceivedBytes).Split('|');

                    lock (_lock)
                    {
                        if (parts[0] == "STATE")
                        {
                            _gotState = true;
                            for (int i = 3; i < parts.Length; i++)       // STATE|tick|ack|id,x,y,도착
                            {
                                string[] f = parts[i].Split(',');
                                if (int.Parse(f[0]) == _myId) _me = (int.Parse(f[1]), int.Parse(f[2]));
                            }
                        }
                        else if (parts[0] == "MOVERS")
                        {
                            _movers.Clear();
                            for (int i = 1; i < parts.Length; i++)
                            {
                                string[] f = parts[i].Split(',');
                                _movers.Add((int.Parse(f[0]), int.Parse(f[1])));
                            }
                        }
                    }
                }
                catch (SocketException) { await Task.Delay(50); }
            }
        }

        // ═══════════════════════════════════════
        // 이동 — 가장 가까운 코인, 없으면 종점으로 (BFS)
        // ═══════════════════════════════════════
        private static async Task MoveLoopAsync()
        {
            while (true)
            {
                await Task.Delay(_speedHack ? MOVE_MS / 10 : MOVE_MS);

                char dir;
                lock (_lock)
                {
                    if (!_inGame || !_gotState || _arrived) continue;
                    dir = NextStep();

                    // 5초마다 내 상태 (멈춰 있으면 왜 멈췄는지 보려고)
                    if (Environment.TickCount64 - _lastStatus > 5000)
                    {
                        _lastStatus = Environment.TickCount64;
                        Log($"  · 위치 {_me} · 남은 코인 {_coins.Count} · 다음 {(dir == ' ' ? "대기" : dir.ToString())}");
                    }
                }
                if (dir == ' ') continue;

                int seq = Interlocked.Increment(ref _seq);
                await SendUdpAsync($"MOVE|{_myId}|{seq}|{dir}");
            }
        }

        /// <summary>
        /// 움직이는 장애물에서 두 칸 안쪽은 피해서 길을 찾고 (STATE 가 조금 늦게 오니 여유를 둠),
        /// 그런 길이 없으면 한 칸 → 장애물 칸만 피하기로 줄여서 다시 찾습니다.
        /// </summary>
        private static char NextStep()
        {
            for (int radius = 2; radius >= 0; radius--)
            {
                char d = NextStep(radius);
                if (d != ' ') return d;
            }
            return ' ';
        }

        private static char NextStep(int radius)
        {
            int h = _map.Length, w = _map[0].Length;

            var danger = new HashSet<(int, int)>();
            foreach (var m in _movers)
            {
                danger.Add(m);
                for (int k = 1; k <= radius; k++)
                    foreach (var (dx, dy) in Dirs) danger.Add((m.X + dx * k, m.Y + dy * k));
            }

            // 코인이 남아 있으면 종점은 밟지 않음 (밟으면 도착 처리되어 더 못 움직임)
            bool goalOpen = _coins.Count == 0;

            bool Free((int X, int Y) c) =>
                c.X >= 0 && c.Y >= 0 && c.X < w && c.Y < h &&
                _map[c.Y][c.X] != '#' && _map[c.Y][c.X] != 'X' && !danger.Contains(c) &&
                (goalOpen || _map[c.Y][c.X] != 'G');

            bool IsTarget((int X, int Y) c) => _coins.Count > 0 ? _coins.ContainsKey(c) : _map[c.Y][c.X] == 'G';

            var prev = new Dictionary<(int, int), (int, int)> { [_me] = _me };
            var q = new Queue<(int X, int Y)>();
            q.Enqueue(_me);

            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                if (IsTarget(cur) && cur != _me)
                {
                    // 처음 한 걸음까지 거슬러 올라감
                    var step = cur;
                    while (prev[step] != _me) step = prev[step];
                    return DirOf(step.X - _me.X, step.Y - _me.Y);
                }
                foreach (var (dx, dy) in Dirs)
                {
                    var n = (cur.X + dx, cur.Y + dy);
                    if (prev.ContainsKey(n) || !Free(n)) continue;
                    prev[n] = cur;
                    q.Enqueue(n);
                }
            }
            return ' ';    // 지금은 길이 막힘 (장애물이 지나가길 기다림)
        }

        private static readonly (int, int)[] Dirs = { (1, 0), (-1, 0), (0, 1), (0, -1) };

        private static char DirOf(int dx, int dy) => (dx, dy) switch
        {
            (0, -1) => 'W',
            (0, 1)  => 'S',
            (-1, 0) => 'A',
            _       => 'D',
        };

        // ═══════════════════════════════════════
        // 보내기
        // ═══════════════════════════════════════
        private static readonly SemaphoreSlim _sendLock = new(1, 1);

        private static async Task SendAsync(object packet)
        {
            byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(packet));
            byte[] all  = new byte[4 + body.Length];
            BitConverter.GetBytes(body.Length).CopyTo(all, 0);
            body.CopyTo(all, 4);

            await _sendLock.WaitAsync();
            try { await _tcp.SendAsync(all, SocketFlags.None); }
            catch (Exception) { }
            finally { _sendLock.Release(); }
        }

        private static async Task SendUdpAsync(string msg)
        {
            byte[] data = Encoding.UTF8.GetBytes(msg);
            await _udp.SendToAsync(new ArraySegment<byte>(data), SocketFlags.None, _udpServer);
        }

        private static async Task<byte[]?> ReceiveExactAsync(int count)
        {
            var buf = new byte[count];
            int got = 0;
            while (got < count)
            {
                int n = await _tcp.ReceiveAsync(new ArraySegment<byte>(buf, got, count - got), SocketFlags.None);
                if (n == 0) return null;
                got += n;
            }
            return buf;
        }

        private static void Log(string msg) =>
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {_nick} | {msg}");
    }
}
