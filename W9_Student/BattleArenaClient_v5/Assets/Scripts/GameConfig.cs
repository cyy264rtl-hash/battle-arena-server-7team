using UnityEngine;

namespace BattleArena
{
    /// <summary>
    /// 게임 전역 설정값 (협동 미로 탈출)
    /// 서버와 클라이언트가 같은 값을 써야 하는 것은 ★ 표시
    /// </summary>
    public static class GameConfig
    {
        // ── 서버 주소 (교수님 PC 에서도 같은 PC 에 서버를 띄우므로 localhost) ──
        public const string SERVER_IP = "127.0.0.1";
        public const int    TCP_PORT  = 7777;   // ★ GameServer.TCP_PORT
        public const int    UDP_PORT  = 7778;   // ★ GameServer.UDP_PORT

        // ── 이동 ──
        //
        //  ★ 서버 GameLoop.STEP_TICKS 와 같아야 합니다 (6주차 내용 그대로)
        //
        //      서버   STEP_TICKS = 4   →  4 x 33ms = 132ms
        //      클라   MOVE_COOLDOWN    =  0.132초
        //
        //  클라가 더 빠르면 입력이 서버 버퍼에 쌓였다가 버려지고(폐기), 예측이 자꾸 틀립니다.
        public const float MOVE_COOLDOWN = 0.132f;

        // ── 닉네임 규칙 (서버 ClientSession.IsValidNickname 과 같음) ──
        public const int NICK_MIN = 2;
        public const int NICK_MAX = 12;

        // ── 색상 ──
        public static readonly Color ColorBackground = new Color(0.10f, 0.12f, 0.23f);
        public static readonly Color ColorFloor      = new Color(0.15f, 0.18f, 0.31f);
        public static readonly Color ColorWall       = new Color(0.36f, 0.40f, 0.58f);
        public static readonly Color ColorObstacle   = new Color(0.95f, 0.33f, 0.35f);
        public static readonly Color ColorMover      = new Color(0.85f, 0.40f, 0.95f);
        public static readonly Color ColorGoal       = new Color(0.20f, 0.70f, 0.42f);
        public static readonly Color ColorCoin       = new Color(0.98f, 0.91f, 0.58f);
        public static readonly Color ColorBigCoin    = new Color(0.98f, 0.66f, 0.20f);
        public static readonly Color ColorMe         = new Color(0.30f, 0.90f, 0.55f);
        public static readonly Color ColorPartner    = new Color(0.40f, 0.68f, 0.98f);

        public static readonly Color ColorGood = new Color(0.18f, 0.75f, 0.44f);
        public static readonly Color ColorBad  = new Color(0.98f, 0.45f, 0.45f);
        public static readonly Color ColorDim  = new Color(0.60f, 0.65f, 0.80f);
    }
}
