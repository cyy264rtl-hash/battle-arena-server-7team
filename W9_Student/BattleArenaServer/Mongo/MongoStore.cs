using System;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  [10주차] MongoDB 연결 담당 (W10 MongoStore 그대로, DB 이름만 coopmaze)
    ///
    ///              MySQL                 Redis                       MongoDB
    ///    ───────   ───────────────────   ─────────────────────────   ─────────────────────────
    ///    연결      함수마다 열고 닫기     ConnectionMultiplexer 하나   MongoClient 하나 (안에 풀)
    ///    이름      데이터베이스 · 테이블   키                          데이터베이스 · 컬렉션
    ///    한 건     한 줄 (칸이 정해짐)     값 하나 · 자료구조           문서 하나 (JSON, 모양 자유)
    ///
    ///  ★ MongoDB 가 없어도 서버는 뜹니다. 판 로그만 남지 않습니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class MongoStore
    {
        public const string DB_NAME   = "coopmaze";
        public const string LOGS_NAME = "match_logs";

        private static IMongoDatabase? _db;

        public static bool IsAvailable => _db != null;

        /// <summary>판 로그 컬렉션 (MySQL 의 테이블 자리)</summary>
        public static IMongoCollection<MatchLog> Logs => _db!.GetCollection<MatchLog>(LOGS_NAME);

        public static async Task<bool> ConnectAsync()
        {
            string config = Db.MongoConfig;
            if (config.Length == 0)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[Mongo] dbsettings.json 에 \"Mongo\" 항목이 없습니다. MongoDB 없이 시작합니다.");
                Console.ResetColor();
                return false;
            }

            try
            {
                // [10주차 TODO 1] MongoDB 연결 확인
                //   new MongoClient 는 아직 연결 안 함 → ping 으로 진짜 붙는지 확인
                //   (MySQL 의 SELECT VERSION() · Redis 의 PING 과 같은 역할)
                var client = new MongoClient(config);
                IMongoDatabase db = client.GetDatabase(DB_NAME);
                await db.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));

                Console.WriteLine($"[Mongo] 연결 성공 — {DB_NAME}");
                _db = db;

                await EnsureIndexesAsync();
                return true;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Mongo] 연결 실패 — {ex.GetType().Name}");
                Console.WriteLine("        MongoDB 없이 시작합니다. 판 로그는 남지 않습니다. (Windows : 서비스 MongoDB 확인)");
                Console.ResetColor();
                _db = null;
                return false;
            }
        }

        /// <summary>
        /// 인덱스 만들기 — 이미 있으면 그냥 지나갑니다 (W10 과 같음)
        ///
        ///   ① match_id 는 겹치면 안 됨 (unique)  → 같은 판 로그를 두 번 넣으면 11000 에러
        ///   ② players.nickname + ended_at 내림차순 → "이 닉네임의 최근 판" 을 빨리
        /// </summary>
        private static async Task EnsureIndexesAsync()
        {
            var keys = Builders<MatchLog>.IndexKeys;
            await Logs.Indexes.CreateManyAsync(new[]
            {
                new CreateIndexModel<MatchLog>(keys.Ascending(x => x.MatchId),
                    new CreateIndexOptions { Unique = true, Name = "uq_match_id" }),
                new CreateIndexModel<MatchLog>(keys.Ascending("players.nickname").Descending(x => x.EndedAt),
                    new CreateIndexOptions { Name = "ix_player_recent" }),
            });
        }
    }
}
