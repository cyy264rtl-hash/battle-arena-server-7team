using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace BattleArena
{
    /// <summary>STATE 안의 플레이어 한 명</summary>
    public class StateRow
    {
        public int  PlayerId;
        public int  X;
        public int  Y;
        public bool Arrived;
    }

    /// <summary>
    /// ═══════════════════════════════════════════════
    /// [5 · 6주차] UDP 조작 전송 · 상태 수신 (협동 미로 탈출 버전)
    ///
    ///   보내기 : HELLO|플레이어ID                 내 UDP 주소를 서버에 알림 (GAME_START 직후)
    ///            MOVE|플레이어ID|시퀀스|W/A/S/D     방향만 보냄. 좌표는 서버가 계산 (6주차)
    ///   받기   : STATE|틱|AckSeq|id,x,y,도착|...   초당 30번
    ///            MOVERS|x,y|x,y                   움직이는 장애물 위치
    ///
    /// ★ v5 와 달라진 점
    ///   - 방향을 DX|DY 숫자 대신 글자 하나로 보냅니다. 서버가 대각선 · 두 칸을 아예 못 받게 하려고.
    ///   - 게임이 시작되기 전엔 서버가 내 UDP 주소를 모르니 HELLO 를 먼저 보냅니다.
    ///   - 시퀀스는 접속 하나 동안 계속 올라갑니다. 서버가 "지난 번호" 를 버리기 때문에
    ///     판이 바뀌어도 1 로 돌아가면 안 됩니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public class UdpNetworkClient
    {
        private Socket _socket;
        private IPEndPoint _serverEndPoint;
        private bool _isRunning;

        private int _playerId;
        private int _seq;

        private readonly ConcurrentQueue<string> _stateQueue  = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<string> _moversQueue = new ConcurrentQueue<string>();

        public bool IsRunning => _isRunning;

        // ═══════════════════════════════════════
        // 시작
        // ═══════════════════════════════════════
        public void Start(int playerId)
        {
            _playerId = playerId;
            _seq      = 0;

            try
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                // 받으려면 Bind 가 필요합니다 (5주차 내용)
                _socket.Bind(new IPEndPoint(IPAddress.Any, 0));

                // 서버가 꺼졌을 때 Windows 가 돌려주는 ICMP 무시
                IgnoreServerDownError();

                _serverEndPoint = new IPEndPoint(IPAddress.Parse(GameConfig.SERVER_IP), GameConfig.UDP_PORT);
                _isRunning = true;

                _ = ReceiveLoopAsync();

                Debug.Log($"[UDP] 시작 (PlayerId {playerId})");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UDP] 시작 실패 : {ex.Message}");
                _isRunning = false;
            }
        }

        private void IgnoreServerDownError()
        {
            if (_socket == null) return;

            try
            {
                const int SIO_UDP_CONNRESET = -1744830452;   // 0x9800000C
                _socket.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
                // Windows 외 플랫폼에는 없는 옵션입니다
            }
        }

        // ═══════════════════════════════════════
        // 보내기
        // ═══════════════════════════════════════

        /// <summary>내 UDP 주소 알리기 — STATE 가 올 때까지 GameManager 가 몇 번 보냅니다</summary>
        public void SendHello()
        {
            if (!_isRunning || _socket == null) return;
            SendRawAsync($"HELLO|{_playerId}");
        }

        /// <summary>
        /// 방향을 보내고, 이번에 쓴 시퀀스 번호를 돌려줍니다 (6주차 예측용)
        ///
        ///   dir : 'W' 위 · 'S' 아래 · 'A' 왼쪽 · 'D' 오른쪽
        /// </summary>
        public int SendMove(char dir)
        {
            if (!_isRunning || _socket == null) return 0;

            _seq++;
            SendRawAsync($"MOVE|{_playerId}|{_seq}|{dir}");
            return _seq;
        }

        private async void SendRawAsync(string msg)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(msg);
                await _socket.SendToAsync(new ArraySegment<byte>(data), SocketFlags.None, _serverEndPoint);
            }
            catch
            {
                // UDP 는 실패해도 넘어갑니다
            }
        }

        // ═══════════════════════════════════════
        // 수신
        // ═══════════════════════════════════════
        private async Task ReceiveLoopAsync()
        {
            byte[] buffer = new byte[4096];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);

            while (_isRunning)
            {
                try
                {
                    var result = await _socket.ReceiveFromAsync(new ArraySegment<byte>(buffer), SocketFlags.None, from);
                    string msg = Encoding.UTF8.GetString(buffer, 0, result.ReceivedBytes);

                    // Unity 는 다른 쓰레드에서 GameObject 를 못 건드립니다.
                    // 큐에 넣어두고 메인 쓰레드에서 꺼냅니다.
                    if (msg.StartsWith("STATE"))       _stateQueue.Enqueue(msg);
                    else if (msg.StartsWith("MOVERS")) _moversQueue.Enqueue(msg);
                }
                catch (SocketException se) when (se.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // 서버가 잠깐 꺼진 것일 뿐입니다. 여기서 break 하면 안 됩니다.
                    continue;
                }
                catch (Exception ex)
                {
                    if (_isRunning) Debug.LogWarning($"[UDP] 수신 중단 : {ex.Message}");
                    break;
                }
            }
        }

        // ═══════════════════════════════════════
        // 메인 쓰레드에서 호출 — 최신 것만 꺼내기
        // ═══════════════════════════════════════

        /// <summary>
        /// 서버가 보낸 최신 상태
        ///
        ///   STATE|1520|152|3,4,7,0|4,9,2,1
        ///              ↑
        ///   "네가 보낸 152번까지 반영했고, 그 결과가 이 좌표다" — 보정의 기준점 (6주차)
        /// </summary>
        public bool TryGetLatestState(out List<StateRow> rows, out int ackSeq)
        {
            rows   = null;
            ackSeq = 0;

            string latest = null;
            while (_stateQueue.TryDequeue(out string msg)) latest = msg;
            if (latest == null) return false;

            string[] parts = latest.Split('|');
            if (parts.Length < 3) return false;
            int.TryParse(parts[2], out ackSeq);

            rows = new List<StateRow>();
            for (int i = 3; i < parts.Length; i++)
            {
                string[] f = parts[i].Split(',');
                if (f.Length < 4) continue;
                if (!int.TryParse(f[0], out int id)) continue;
                if (!int.TryParse(f[1], out int x))  continue;
                if (!int.TryParse(f[2], out int y))  continue;

                rows.Add(new StateRow { PlayerId = id, X = x, Y = y, Arrived = f[3] == "1" });
            }
            return true;
        }

        /// <summary>움직이는 장애물 최신 위치 (MOVERS|x,y|x,y)</summary>
        public bool TryGetLatestMovers(out List<Vector2Int> movers)
        {
            movers = null;

            string latest = null;
            while (_moversQueue.TryDequeue(out string msg)) latest = msg;
            if (latest == null) return false;

            movers = new List<Vector2Int>();
            string[] parts = latest.Split('|');
            for (int i = 1; i < parts.Length; i++)
            {
                string[] f = parts[i].Split(',');
                if (f.Length < 2) continue;
                if (int.TryParse(f[0], out int x) && int.TryParse(f[1], out int y))
                    movers.Add(new Vector2Int(x, y));
            }
            return true;
        }

        /// <summary>판이 바뀔 때 지난 판의 STATE 를 버립니다</summary>
        public void ClearQueues()
        {
            while (_stateQueue.TryDequeue(out _)) { }
            while (_moversQueue.TryDequeue(out _)) { }
        }

        // ═══════════════════════════════════════
        // 종료
        // ═══════════════════════════════════════
        public void Stop()
        {
            _isRunning = false;

            try { _socket?.Close(); } catch { }
            _socket = null;

            Debug.Log("[UDP] 종료");
        }
    }
}
