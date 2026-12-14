using System.Collections.Generic;
using System.Threading.Tasks;
using MongoDB.Driver;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  [10주차] 판 로그 저장 · 조회 (W10 TODO 2 · 3 · 4)
    ///
    ///    SQL                                         MongoDB (C#)
    ///    ─────────────────────────────────────────   ──────────────────────────────────────────────
    ///    INSERT INTO … VALUES (…)                    Logs.InsertOneAsync(문서)
    ///    SELECT … WHERE match_id = 7                 Logs.Find(x => x.MatchId == 7).FirstOrDefaultAsync()
    ///    … WHERE 홍길동이 참가한 판                   Filter.Eq("players.nickname", "홍길동")   ← 배열 안을 바로 찾음
    ///      ORDER BY ended_at DESC LIMIT 5              .SortByDescending(x => x.EndedAt).Limit(5)
    ///
    ///  ★ 필터는 Builders(또는 람다)로 만든다 — 문자열로 조립하지 않는다 (8주차 인젝션과 같은 원칙)
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class MatchLogRepository
    {
        /// <summary>판 로그 하나 넣기 (넣고 나면 log.Id 에 ObjectId 가 채워짐)</summary>
        public static async Task InsertAsync(MatchLog log)
            => await MongoStore.Logs.InsertOneAsync(log);

        /// <summary>이 닉네임이 참가한 최근 판 n개 (최신부터)</summary>
        public static async Task<List<MatchLog>> RecentByNicknameAsync(string nickname, int n)
        {
            var filter = Builders<MatchLog>.Filter.Eq("players.nickname", nickname);
            return await MongoStore.Logs.Find(filter)
                                        .SortByDescending(x => x.EndedAt)
                                        .Limit(n)
                                        .ToListAsync();
        }

        /// <summary>MySQL 판 번호로 판 로그 찾기 (없으면 null)</summary>
        public static async Task<MatchLog?> FindByMatchIdAsync(long matchId)
            => await MongoStore.Logs.Find(x => x.MatchId == matchId).FirstOrDefaultAsync();

        /// <summary>판 로그 개수</summary>
        public static async Task<long> CountAsync()
            => await MongoStore.Logs.CountDocumentsAsync(FilterDefinition<MatchLog>.Empty);
    }
}
