namespace BattleArenaServer
{
    /// <summary>
    /// TCP 패킷 종류 (협동 미로 탈출)
    ///
    /// 형식은 3주차 그대로 [본문 길이 4바이트][JSON 본문] 입니다.
    /// 번호는 DB설계/README.md 6장 통신 규약을 따랐습니다.
    /// 방 입장 코드는 이번 버전에서 생략하고, 같은 스테이지를 고른 두 명을 서버가 자동으로 묶습니다.
    /// </summary>
    public static class PacketType
    {
        // ── 접속 ──
        public const int NICKNAME_REQ  = 1;    // 클라 → 서버
        public const int NICKNAME_OK   = 2;    // 서버 → 클라
        public const int NICKNAME_FAIL = 3;    // 서버 → 클라

        // ── 채팅 (같은 방 사람끼리) ──
        public const int CHAT      = 5;        // 클라 → 서버
        public const int CHAT_ECHO = 6;        // 서버 → 클라

        // ── 매칭 (방 코드 대신 자동 매칭) ──
        public const int MATCH_REQ    = 10;    // 클라 → 서버   스테이지를 골라 상대 찾기
        public const int MATCH_WAIT   = 11;    // 서버 → 클라   상대를 기다리는 중
        public const int MATCH_CANCEL = 15;    // 클라 → 서버   기다리기 취소 / 게임 중이면 나가기

        // ── 게임 ──
        public const int GAME_START     = 20;  // 맵 · 시작 위치 · 코인
        public const int COIN_PICKED    = 21;
        public const int PLAYER_DIED    = 22;  // 재시작 (새 시작 위치 · 코인 다시 배치)
        public const int PLAYER_ARRIVED = 23;  // 종점 도착, 상대 기다리는 중
        public const int STAGE_CLEAR    = 24;
        public const int PARTNER_LEFT   = 25;
        public const int CLEAR_RANK     = 26;  // 저장이 끝난 뒤 순위 (저장 큐가 보냄)

        // ── 랭킹 ──
        public const int RANKING_REQ = 30;     // 클라 → 서버
        public const int RANKING     = 31;     // 서버 → 클라

        // ── 공지 (입장 · 퇴장 · 에러 안내) ──
        public const int NOTICE = 40;
    }

    /// <summary>
    /// UDP 패킷 (문자열, '|' 로 구분)
    ///
    ///   클라 → 서버   HELLO|playerId                  UDP 주소 등록 (GAME_START 받은 직후)
    ///   클라 → 서버   MOVE|playerId|seq|dir            dir = W A S D
    ///   서버 → 클라   STATE|tick|ackSeq|id,x,y,도착|...  초당 30번, ackSeq 는 받는 사람 것
    ///   서버 → 클라   MOVERS|x,y|x,y                   움직이는 장애물 위치
    ///
    /// 6주차와 같은 원칙입니다. 클라는 방향만 보내고 좌표는 서버가 계산합니다.
    /// </summary>
    public static class UdpPacket
    {
        public const string HELLO  = "HELLO";
        public const string MOVE   = "MOVE";
        public const string STATE  = "STATE";
        public const string MOVERS = "MOVERS";
    }

    // ═══════════════════════════════════════
    // 클라 → 서버
    // ═══════════════════════════════════════

    public class NicknameReqPacket
    {
        public int    Type     { get; set; } = PacketType.NICKNAME_REQ;
        public string Nickname { get; set; } = "";
    }

    public class ChatPacket
    {
        public int    Type    { get; set; } = PacketType.CHAT;
        public string Message { get; set; } = "";
    }

    public class MatchReqPacket
    {
        public int Type    { get; set; } = PacketType.MATCH_REQ;
        public int StageId { get; set; }
    }

    public class RankingReqPacket
    {
        public int Type    { get; set; } = PacketType.RANKING_REQ;
        public int StageId { get; set; }
    }

    // ═══════════════════════════════════════
    // 서버 → 클라
    // ═══════════════════════════════════════

    public class NicknameOkPacket
    {
        public int    Type     { get; set; } = PacketType.NICKNAME_OK;
        public int    PlayerId { get; set; }
        public string Nickname { get; set; } = "";
        public string Message  { get; set; } = "";

        /// <summary>고를 수 있는 스테이지 "id,이름|id,이름"</summary>
        public string Stages   { get; set; } = "";
    }

    public class NicknameFailPacket
    {
        public int    Type   { get; set; } = PacketType.NICKNAME_FAIL;
        public string Reason { get; set; } = "";   // DUPLICATE / INVALID
    }

    public class ChatEchoPacket
    {
        public int    Type     { get; set; } = PacketType.CHAT_ECHO;
        public string Nickname { get; set; } = "";
        public string Message  { get; set; } = "";
    }

    public class NoticePacket
    {
        public int    Type    { get; set; } = PacketType.NOTICE;
        public string Message { get; set; } = "";
    }

    public class MatchWaitPacket
    {
        public int    Type    { get; set; } = PacketType.MATCH_WAIT;
        public int    StageId { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// 게임 시작
    ///
    ///   Map      한 줄에 한 행. '#' 벽 · '.' 빈칸 · 'X' 장애물 · 'G' 종점
    ///            (코인 · 출발점 · 움직이는 장애물은 지우고 따로 보냅니다)
    ///   Players  "id,닉네임,x,y|id,닉네임,x,y"
    ///   Coins    "x,y,종류|..."      종류 1 코인 · 2 큰 코인 (item_types.id)
    ///   Movers   "x,y|x,y"           움직이는 장애물 처음 위치
    /// </summary>
    public class GameStartPacket
    {
        public int      Type      { get; set; } = PacketType.GAME_START;
        public string   RoomCode  { get; set; } = "";
        public int      StageId   { get; set; }
        public string   StageName { get; set; } = "";
        public int      Width     { get; set; }
        public int      Height    { get; set; }
        public string[] Map       { get; set; } = new string[0];
        public string   Players   { get; set; } = "";
        public string   Coins     { get; set; } = "";
        public string   Movers    { get; set; } = "";
        public int      Attempt   { get; set; }
    }

    public class CoinPickedPacket
    {
        public int Type      { get; set; } = PacketType.COIN_PICKED;
        public int PlayerId  { get; set; }
        public int X         { get; set; }
        public int Y         { get; set; }
        public int Points    { get; set; }
        public int TeamScore { get; set; }
    }

    /// <summary>
    /// 한 명이라도 장애물에 닿으면 둘 다 새 출발점에서 다시 시작합니다
    ///   DeadIds  "3,4"  (둘이 동시에 죽으면 둘 다)
    ///   Players · Coins 형식은 GAME_START 와 같습니다
    /// </summary>
    public class PlayerDiedPacket
    {
        public int    Type    { get; set; } = PacketType.PLAYER_DIED;
        public string DeadIds { get; set; } = "";
        public int    Attempt { get; set; }
        public string Players { get; set; } = "";
        public string Coins   { get; set; } = "";
    }

    public class PlayerArrivedPacket
    {
        public int Type     { get; set; } = PacketType.PLAYER_ARRIVED;
        public int PlayerId { get; set; }
    }

    /// <summary>
    /// 클리어
    ///   Board  "id,닉네임,코인,점수,사망|..."  (사람별 기록)
    ///   순위는 DB 저장이 끝나야 알 수 있어서 CLEAR_RANK 로 따로 옵니다
    /// </summary>
    public class StageClearPacket
    {
        public int    Type        { get; set; } = PacketType.STAGE_CLEAR;
        public int    StageId     { get; set; }
        public int    TeamScore   { get; set; }
        public int    ClearTimeMs { get; set; }
        public int    Attempts    { get; set; }
        public string Board       { get; set; } = "";
    }

    public class PartnerLeftPacket
    {
        public int    Type    { get; set; } = PacketType.PARTNER_LEFT;
        public string Message { get; set; } = "";
    }

    public class ClearRankPacket
    {
        public int Type    { get; set; } = PacketType.CLEAR_RANK;
        public int StageId { get; set; }
        public int Rank    { get; set; }   // 0 이면 순위를 못 구함 (Redis · DB 없음)
        public int Total   { get; set; }
    }

    /// <summary>
    /// 랭킹 TOP 10
    ///   Board  "순위,닉1,닉2,팀점수,클리어ms,시도|..."
    ///   Source "Redis" 또는 "MySQL" (어디서 읽었는지)
    /// </summary>
    public class RankingPacket
    {
        public int    Type    { get; set; } = PacketType.RANKING;
        public int    StageId { get; set; }
        public string Board   { get; set; } = "";
        public string Source  { get; set; } = "";
    }
}
