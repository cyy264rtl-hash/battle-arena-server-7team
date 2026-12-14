using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BattleArenaServer
{
    /// <summary>
    /// TCP 수신 쓰레드가 게임 루프에게 맡기는 일
    ///
    /// 매칭 · 나가기도 방 상태를 바꾸는 일이라 틱 안에서만 처리합니다.
    /// 수신 쓰레드가 직접 방을 만들면 틱과 동시에 같은 방을 건드리게 되고,
    /// 그러면 6주차에 없앤 lock 이 다시 필요해집니다.
    /// UdpServer 가 입력을 큐에 넣기만 하는 것과 같은 모양입니다.
    /// </summary>
    public enum LoopCommandKind { MatchRequest, Cancel, Disconnect }

    public struct LoopCommand
    {
        public LoopCommandKind Kind;
        public ClientSession   Session;
        public int             StageId;
    }

    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  게임 루프 (6주차 틱 루프를 방 여러 개로 늘린 것)
    ///
    ///  ── 틱 하나에서 일어나는 일 ──
    ///
    ///      0. 맡긴 일   매칭 · 취소 · 접속 끊김 처리
    ///      1. 받기     쌓인 UDP 입력을 검사해서 사람별 줄에 세움
    ///      2. 걸음     각 줄에서 "딱 하나" 꺼내 좌표를 계산 (걸음 쿨타임)
    ///      3. 판정     방마다 장애물 → 코인 → 종점
    ///      4. 알리기   방마다 STATE · MOVERS 전송
    ///
    ///  속도핵 방어(입력 줄 상한 · 걸음 쿨타임)와 AckSeq 는 6주차 그대로입니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public class GameLoop
    {
        /// <summary>틱 간격 (33ms ≒ 초당 30번)</summary>
        private const int TICK_MS = 33;

        /// <summary>한 사람 줄에 쌓아둘 수 있는 입력 개수 (6주차 핵심 상수 ①)</summary>
        private const int MAX_PENDING = 5;

        /// <summary>한 걸음에 필요한 틱 수 (6주차 핵심 상수 ② · 클라 이동 쿨다운 0.132초와 같게)</summary>
        private const int STEP_TICKS = 4;

        /// <summary>--nodefense : 걸음 쿨타임 · 입력 줄 상한을 끔 (속도핵 시연용)</summary>
        public static bool DefenseOff = false;

        /// <summary>방 입장 코드에 쓰는 글자 (0 · O · 1 · I 제외, README 8장)</summary>
        private const string CODE_CHARS = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        private readonly UdpServer _udp;
        private readonly Random _rng = new Random();

        private readonly ConcurrentQueue<LoopCommand> _commands = new();

        // ── 아래는 전부 틱 안에서만 건드립니다 ──
        private readonly Dictionary<int, Queue<InputCommand>> _pending = new();
        private readonly Dictionary<int, ClientSession> _waiting = new();   // 스테이지 id → 기다리는 사람
        private readonly Dictionary<int, Room> _rooms = new();
        private int _nextRoomId;

        private long _tick;
        private long _inputCount;
        private long _rejectCount;
        private long _dropCount;

        public long Tick        => _tick;
        public long InputCount  => _inputCount;
        public long RejectCount => _rejectCount;
        public long DropCount   => _dropCount;

        // 통계 출력용 (다른 쓰레드에서 읽음 · 대충 맞으면 됨)
        public int RoomCount    { get; private set; }
        public int WaitingCount { get; private set; }

        public GameLoop(UdpServer udp)
        {
            _udp = udp;
        }

        /// <summary>TCP 수신 쓰레드가 부릅니다. 넣기만 하고 바로 돌아갑니다.</summary>
        public void Post(LoopCommand cmd) => _commands.Enqueue(cmd);

        // ═══════════════════════════════════════
        // 루프
        // ═══════════════════════════════════════
        public async Task RunAsync()
        {
            Console.WriteLine($"[게임] 틱 루프 시작 ({1000 / TICK_MS}fps · 스테이지 {StageCatalog.Count}개)");
            Console.WriteLine($"[게임] 입력 버퍼 {MAX_PENDING}개 · 걸음 쿨타임 {STEP_TICKS}틱({STEP_TICKS * TICK_MS}ms)");
            Console.WriteLine();

            // ── 틱 시계 ──
            //   Task.Delay(33) 은 Windows 타이머 단위(약 15.6ms) 때문에 실제로는 46ms 쯤 쉽니다.
            //   그대로 두면 초당 30틱이 아니라 22틱이 되고, 걸음(4틱)이 132ms 가 아니라 180ms 가 됩니다.
            //   그러면 클라는 132ms 마다 보내는데 서버는 180ms 마다 꺼내서 입력이 계속 밀립니다.
            //   (처음 테스트에서 '폐기' 가 수백 개 나온 이유)
            //
            //   그래서 "몇 번째 틱이 몇 ms 에 돌아야 하는지" 를 Stopwatch 로 계산하고,
            //   늦었으면 쉬지 않고 바로 다음 틱을 돌려 따라잡습니다. 평균 30틱이 맞춰집니다.
            var clock = System.Diagnostics.Stopwatch.StartNew();

            while (true)
            {
                long dueMs = (_tick + 1) * TICK_MS;
                long waitMs = dueMs - clock.ElapsedMilliseconds;
                if (waitMs > 0) await Task.Delay((int)waitMs);
                _tick++;

                try
                {
                    HandleCommands();                // 0
                    IntakeInputs();                  // 1
                    StepRooms();                     // 2 · 3

                    foreach (var room in _rooms.Values)
                        await room.BroadcastStateAsync(_udp, _tick);   // 4
                }
                catch (Exception ex)
                {
                    // 틱 하나에서 예외가 나도 루프는 살아 있어야 합니다.
                    // 루프가 죽으면 모든 방이 멈춥니다.
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[게임] 틱 {_tick} 에러 : {ex}");
                    Console.ResetColor();
                }

                RoomCount    = _rooms.Count;
                WaitingCount = _waiting.Count;
            }
        }

        // ═══════════════════════════════════════
        // 0. 매칭 · 취소 · 접속 끊김
        // ═══════════════════════════════════════
        private void HandleCommands()
        {
            while (_commands.TryDequeue(out LoopCommand cmd))
            {
                ClientSession s = cmd.Session;

                switch (cmd.Kind)
                {
                    case LoopCommandKind.MatchRequest:
                        HandleMatchRequest(s, cmd.StageId);
                        break;

                    case LoopCommandKind.Cancel:
                        if (s.Room != null) LeaveRoom(s);
                        else                RemoveWaiting(s);
                        break;

                    case LoopCommandKind.Disconnect:
                        RemoveWaiting(s);
                        if (s.Room != null) LeaveRoom(s);
                        _pending.Remove(s.PlayerId);
                        break;
                }
            }
        }

        private void HandleMatchRequest(ClientSession s, int stageId)
        {
            if (!s.IsConnected) return;
            if (s.Room != null) return;                       // 게임 중에는 무시

            Stage? stage = StageCatalog.Find(stageId);
            if (stage == null)
            {
                _ = s.SendAsync(new NoticePacket { Message = $"{stageId}번 스테이지가 없습니다." });
                return;
            }

            RemoveWaiting(s);                                 // 다른 스테이지를 기다리던 중이면 바꿈

            // 같은 스테이지를 기다리는 사람이 있으면 바로 방을 만듭니다
            if (_waiting.TryGetValue(stageId, out ClientSession? other) && other.IsConnected && other != s)
            {
                _waiting.Remove(stageId);
                other.WaitingStage = 0;
                CreateRoom(stage, other, s);
                return;
            }

            _waiting[stageId] = s;
            s.WaitingStage = stageId;
            Console.WriteLine($"[매칭] {s.Nickname} → {stage.Name} 대기");

            _ = s.SendAsync(new MatchWaitPacket
            {
                StageId = stageId,
                Message = $"[{stage.Name}] 함께할 사람을 기다리는 중입니다...",
            });
        }

        private void RemoveWaiting(ClientSession s)
        {
            if (s.WaitingStage == 0) return;
            if (_waiting.TryGetValue(s.WaitingStage, out var w) && w == s)
                _waiting.Remove(s.WaitingStage);
            s.WaitingStage = 0;
        }

        private void CreateRoom(Stage stage, ClientSession a, ClientSession b)
        {
            int id = ++_nextRoomId;
            var room = new Room(id, NewRoomCode(), stage, a, b, _rng);
            _rooms[id] = room;

            foreach (var p in room.Players)
            {
                p.Session.Room         = room;
                p.Session.NextStepTick = 0;
                ClearPending(p.Session);
            }

            Console.WriteLine($"[방 {room.Code}] {stage.Name} 시작 — {a.Nickname} · {b.Nickname}");

            room.Start();
            GameServer.Instance.SaveQueue.EnqueueStart(room);   // matches 에 PLAYING 으로 한 줄
        }

        /// <summary>6자리 입장 코드 (지금 열린 방끼리 안 겹치게)</summary>
        private string NewRoomCode()
        {
            while (true)
            {
                var chars = new char[6];
                for (int i = 0; i < chars.Length; i++)
                    chars[i] = CODE_CHARS[_rng.Next(CODE_CHARS.Length)];

                string code = new string(chars);
                bool used = false;
                foreach (var r in _rooms.Values) used |= r.Code == code;
                if (!used) return code;
            }
        }

        private void LeaveRoom(ClientSession s)
        {
            Room? room = s.Room;
            if (room == null) return;

            room.Abandon(s.PlayerId);
            CloseRoom(room);
        }

        private void CloseRoom(Room room)
        {
            _rooms.Remove(room.Id);
            foreach (var p in room.Players)
            {
                if (p.Session.Room == room) p.Session.Room = null;
                ClearPending(p.Session);
            }
        }

        // ═══════════════════════════════════════
        // 1. 받기 — 검사해서 줄에 세우기만 합니다
        // ═══════════════════════════════════════
        private void IntakeInputs()
        {
            while (_udp.Inputs.TryDequeue(out InputCommand cmd))
            {
                _inputCount++;

                // ── 검사 1 : 로그인한 사람인가 ──
                ClientSession? s = GameServer.Instance.FindSession(cmd.PlayerId);
                if (s == null) { _rejectCount++; continue; }

                // ── 검사 2 : 정말 그 사람이 보낸 건가 (README 6장 · 8장) ──
                //   처음 주소는 TCP 로 접속한 IP 와 같을 때만 등록합니다.
                //   남의 playerId 를 적어서 보내도 IP 가 다르면 등록이 안 됩니다.
                if (cmd.IsHello || s.UdpEndPoint == null)
                {
                    if (!s.SameIp(cmd.From)) { _rejectCount++; continue; }

                    if (!Equals(s.UdpEndPoint, cmd.From))
                    {
                        s.UdpEndPoint = cmd.From;
                        Console.WriteLine($"[UDP] {s.Nickname} 주소 등록 : {cmd.From}");
                    }
                    if (cmd.IsHello) continue;
                }
                else if (!Equals(s.UdpEndPoint, cmd.From))
                {
                    _rejectCount++;
                    continue;
                }

                // ── 검사 3 : 게임 중인가 ──
                if (s.Room == null) { _rejectCount++; continue; }

                // ── 검사 4 : 지난 번호인가 (UDP 는 순서를 보장하지 않음) ──
                if (cmd.Seq <= s.LastSeq) { _rejectCount++; continue; }
                s.LastSeq = cmd.Seq;

                // ── 검사 5 : 한 칸짜리 방향인가 (대각선 · 두 칸 거부) ──
                if (Math.Abs(cmd.Dx) + Math.Abs(cmd.Dy) != 1) { _rejectCount++; continue; }

                // ── 통과 : 줄에 세운다 (꽉 찼으면 가장 오래된 것을 버림 · 6주차 그대로) ──
                if (!_pending.TryGetValue(cmd.PlayerId, out Queue<InputCommand>? q))
                {
                    q = new Queue<InputCommand>();
                    _pending[cmd.PlayerId] = q;
                }

                if (!DefenseOff && q.Count >= MAX_PENDING)
                {
                    q.Dequeue();
                    _dropCount++;
                }

                q.Enqueue(cmd);
            }
        }

        // ═══════════════════════════════════════
        // 2 · 3. 걸음 + 판정 (방마다)
        // ═══════════════════════════════════════
        private void StepRooms()
        {
            List<Room>? done = null;

            foreach (var room in _rooms.Values)
            {
                // 이번 틱 움직이기 전 위치 (장애물과 엇갈려 지나가는 것을 잡으려고)
                var before = new Dictionary<int, (int X, int Y)>();

                foreach (var p in room.Players)
                {
                    before[p.Id] = (p.X, p.Y);

                    ClientSession s = p.Session;
                    if (!DefenseOff && _tick < s.NextStepTick) continue;
                    if (!_pending.TryGetValue(s.PlayerId, out var q) || q.Count == 0) continue;

                    InputCommand cmd = q.Dequeue();
                    s.NextStepTick = _tick + STEP_TICKS;
                    s.AckSeq       = cmd.Seq;               // "네 몇 번까지 반영했다" 영수증

                    room.MovePlayer(p, cmd.Dx, cmd.Dy);
                }

                TickResult result = room.Tick(_tick, before);

                if (result == TickResult.Died)
                {
                    // 재시작 위치로 옮겼으니 죽기 전에 눌러 둔 입력은 버립니다.
                    // 안 버리면 새 출발점에서 옛 입력대로 몇 칸 걸어가 버립니다.
                    foreach (var p in room.Players) ClearPending(p.Session);
                }

                if (room.Finished) (done ??= new List<Room>()).Add(room);
            }

            if (done != null)
                foreach (var room in done) CloseRoom(room);
        }

        /// <summary>
        /// 입력 줄 비우기 — AckSeq 를 받은 번호까지 올려 둡니다
        ///
        /// 클라는 AckSeq 이후 입력만 다시 적용해 예측하므로,
        /// 버린 입력까지 "처리됨" 으로 알려야 서버 위치로 바로 맞춰집니다.
        /// </summary>
        private void ClearPending(ClientSession s)
        {
            if (_pending.TryGetValue(s.PlayerId, out var q)) q.Clear();
            s.AckSeq = s.LastSeq;
        }

        // ═══════════════════════════════════════
        // 콘솔 명령용 (다른 쓰레드에서 읽기만)
        // ═══════════════════════════════════════
        public List<string> DescribeRooms()
        {
            var list = new List<string>();
            try
            {
                foreach (var r in new List<Room>(_rooms.Values))
                {
                    list.Add($"  [{r.Code}] {r.Stage.Name} · {r.Players[0].Session.Nickname} · " +
                             $"{r.Players[1].Session.Nickname} · {r.Attempt}번째 시도 · 팀 {r.TeamScore}점");
                }
            }
            catch (InvalidOperationException)
            {
                // 틱이 방 목록을 바꾸는 중이었음. 콘솔 출력용이라 한 번 못 보여줘도 괜찮습니다.
            }
            return list;
        }
    }
}
