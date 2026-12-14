using System;
using System.Collections.Generic;
using System.Linq;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  [10주차] 판 로그 문서 — MongoDB 에 이 모양 그대로 들어갑니다
    ///
    ///  {
    ///    "_id"          : ObjectId("…"),
    ///    "match_id"     : 7,                  ← MySQL matches.id (두 DB 를 잇는 고리)
    ///    "room_code"    : "K7M2QX",
    ///    "stage_id"     : 2, "stage_name": "움직이는 벽",
    ///    "status"       : "CLEAR",            (CLEAR / ABANDON)
    ///    "attempts"     : 3, "clear_time_ms": 41250, "team_score": 90,
    ///    "started_at"   : ISODate("…"), "ended_at": ISODate("…"),
    ///    "players"      : [ { "db_id": 1, "nickname": "홍길동", "coins": 3, "deaths": 1, "score": 70 }, … ],
    ///    "events"       : [ { "t": 3.2,  "type": "pickup", "who": "홍길동", "item": "coin", "points": 10, "x": 6, "y": 1 },
    ///                       { "t": 9.8,  "type": "death",  "who": "김철수", "x": 10, "y": 1, "attempt": 1, "cause": "장애물" },
    ///                       { "t": 9.8,  "type": "restart","attempt": 2 },
    ///                       { "t": 40.1, "type": "arrive", "who": "홍길동", "x": 13, "y": 7 }, … ]
    ///  }
    ///
    ///  ★ 사건마다 모양이 다릅니다 (pickup 은 item · points, death 는 cause).
    ///    MySQL 이면 칸을 다 만들고 NULL 로 채우거나 종류마다 테이블을 나눠야 합니다.
    ///    [BsonIgnoreIfNull] 로 안 쓰는 칸은 문서에 아예 안 넣습니다. (11주차 예제 M 3번)
    /// ═══════════════════════════════════════════════
    /// </summary>
    [BsonIgnoreExtraElements]
    public class MatchLog
    {
        [BsonId]                       public ObjectId        Id          { get; set; }
        [BsonElement("match_id")]      public long            MatchId     { get; set; }
        [BsonElement("room_code")]     public string          RoomCode    { get; set; } = "";
        [BsonElement("stage_id")]      public int             StageId     { get; set; }
        [BsonElement("stage_name")]    public string          StageName   { get; set; } = "";
        [BsonElement("status")]        public string          Status      { get; set; } = "";
        [BsonElement("attempts")]      public int             Attempts    { get; set; }
        [BsonElement("clear_time_ms"), BsonIgnoreIfNull] public int? ClearTimeMs { get; set; }
        [BsonElement("team_score")]    public int             TeamScore   { get; set; }
        [BsonElement("started_at")]    public DateTime        StartedAt   { get; set; }
        [BsonElement("ended_at")]      public DateTime        EndedAt     { get; set; }
        [BsonElement("players")]       public List<LogPlayer> Players     { get; set; } = new List<LogPlayer>();
        [BsonElement("events")]        public List<LogEvent>  Events      { get; set; } = new List<LogEvent>();

        /// <summary>저장 큐의 MatchRecord + MySQL 판 번호 → 판 로그 문서</summary>
        public static MatchLog From(MatchRecord m, long matchId) => new MatchLog
        {
            MatchId     = matchId,
            RoomCode    = m.RoomCode,
            StageId     = m.StageId,
            StageName   = m.StageName,
            Status      = m.Status,
            Attempts    = m.Attempts,
            ClearTimeMs = m.ClearTimeMs,
            TeamScore   = m.TeamScore,
            StartedAt   = m.StartedAt.ToUniversalTime(),
            EndedAt     = m.EndedAt.ToUniversalTime(),
            Players     = m.Entries.Select(e => new LogPlayer
            {
                DbId = e.PlayerId, Nickname = e.Nickname, Coins = e.Coins, Deaths = e.Deaths, Score = e.Score,
            }).ToList(),
            Events      = m.Events.Select(e => new LogEvent
            {
                T = e.T, Type = e.Type, Who = e.Who, Item = e.Item, Points = e.Points,
                X = e.X, Y = e.Y, Attempt = e.Attempt, Cause = e.Cause,
            }).ToList(),
        };
    }

    [BsonIgnoreExtraElements]
    public class LogPlayer
    {
        [BsonElement("db_id")]    public int    DbId     { get; set; }
        [BsonElement("nickname")] public string Nickname { get; set; } = "";
        [BsonElement("coins")]    public int    Coins    { get; set; }
        [BsonElement("deaths")]   public int    Deaths   { get; set; }
        [BsonElement("score")]    public int    Score    { get; set; }
    }

    [BsonIgnoreExtraElements]
    public class LogEvent
    {
        [BsonElement("t")]       public double  T       { get; set; }
        [BsonElement("type")]    public string  Type    { get; set; } = "";
        [BsonElement("who"),     BsonIgnoreIfNull] public string? Who     { get; set; }
        [BsonElement("item"),    BsonIgnoreIfNull] public string? Item    { get; set; }
        [BsonElement("points"),  BsonIgnoreIfNull] public int?    Points  { get; set; }
        [BsonElement("x"),       BsonIgnoreIfNull] public int?    X       { get; set; }
        [BsonElement("y"),       BsonIgnoreIfNull] public int?    Y       { get; set; }
        [BsonElement("attempt"), BsonIgnoreIfNull] public int?    Attempt { get; set; }
        [BsonElement("cause"),   BsonIgnoreIfNull] public string? Cause   { get; set; }
    }
}
