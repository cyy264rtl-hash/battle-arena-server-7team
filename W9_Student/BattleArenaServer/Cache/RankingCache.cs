using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  [9주차 → 기말] 스테이지별 랭킹 — Redis Sorted Set
    ///
    ///    maze:rank:{스테이지}   Sorted Set   멤버 = matches.id   점수 = 정렬용 숫자
    ///    maze:match:{matches.id}  String     "닉1,닉2,팀점수,클리어ms,시도"
    ///
    ///  ── 정렬 기준이 세 개인데 점수는 하나 ──
    ///
    ///    9주차는 최고 점수 하나로 줄 세웠습니다.
    ///    미로 탈출은 ① 팀 점수 높은 순 ② 시간 짧은 순 ③ 시도 적은 순 이라
    ///    셋을 숫자 하나에 자릿수로 나눠 담습니다.
    ///
    ///        팀점수 × 10^9  +  (9999999 − 클리어ms) × 100  +  (99 − 시도)
    ///        └ 앞자리 ┘        └ 가운데 7자리 ┘               └ 끝 2자리 ┘
    ///
    ///    시간 · 시도는 "작을수록 좋음" 이라 최댓값에서 빼서 뒤집었습니다.
    ///    그러면 ZREVRANGE (큰 점수부터) 한 번으로 세 기준이 다 맞습니다.
    ///    double 은 정수를 2^53(약 9×10^15)까지 정확히 담으니 팀 점수 900만까지 안전합니다.
    ///
    ///  ★ 원본은 MySQL (v_rankings), Redis 는 빠른 사본입니다.
    ///    Redis 가 비어 있으면 MySQL 에서 다시 채웁니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class RankingCache
    {
        private const int MAX_MS      = 9_999_999;   // 약 2시간 46분
        private const int MAX_ATTEMPT = 99;

        public static string RankKey(int stageId)  => $"maze:rank:{stageId}";
        public static string InfoKey(long matchId) => $"maze:match:{matchId}";

        public static double ScoreOf(int teamScore, int clearMs, int attempts)
        {
            int ms = Math.Clamp(clearMs, 0, MAX_MS);
            int at = Math.Clamp(attempts, 0, MAX_ATTEMPT);
            return teamScore * 1_000_000_000d + (MAX_MS - ms) * 100d + (MAX_ATTEMPT - at);
        }

        /// <summary>클리어한 판 하나 넣기 (MySQL 저장이 끝난 "뒤에" 부름)</summary>
        public static async Task AddAsync(ClearRecord r)
        {
            IDatabase db = RedisCache.Db0;
            await db.StringSetAsync(InfoKey(r.MatchId),
                $"{r.Nick1},{r.Nick2},{r.TeamScore},{r.ClearTimeMs},{r.Attempts}");
            await db.SortedSetAddAsync(RankKey(r.StageId), r.MatchId, ScoreOf(r.TeamScore, r.ClearTimeMs, r.Attempts));
        }

        /// <summary>몇 위인지 (1부터) · 전체 몇 판인지</summary>
        public static async Task<(int Rank, int Total)> RankOfAsync(int stageId, long matchId)
        {
            IDatabase db = RedisCache.Db0;
            long? rank  = await db.SortedSetRankAsync(RankKey(stageId), matchId, Order.Descending);
            long  total = await db.SortedSetLengthAsync(RankKey(stageId));
            return rank == null ? (0, (int)total) : ((int)rank.Value + 1, (int)total);
        }

        /// <summary>
        /// TOP N — ZREVRANGE 0 N-1 로 판 번호를 받고, 판 정보는 MGET 한 번으로
        /// (판마다 GET 을 따로 보내면 N 번 왕복합니다)
        /// </summary>
        public static async Task<List<ClearRecord>> TopAsync(int stageId, int count)
        {
            IDatabase db = RedisCache.Db0;
            RedisValue[] ids = await db.SortedSetRangeByRankAsync(RankKey(stageId), 0, count - 1, Order.Descending);

            var list = new List<ClearRecord>();
            if (ids.Length == 0) return list;

            var keys = new RedisKey[ids.Length];
            for (int i = 0; i < ids.Length; i++) keys[i] = InfoKey((long)ids[i]);
            RedisValue[] infos = await db.StringGetAsync(keys);

            for (int i = 0; i < ids.Length; i++)
            {
                string[] f = ((string?)infos[i] ?? "").Split(',');
                if (f.Length < 5) continue;       // 정보가 지워졌으면 건너뜀

                list.Add(new ClearRecord
                {
                    StageId     = stageId,
                    MatchId     = (long)ids[i],
                    Nick1       = f[0],
                    Nick2       = f[1],
                    TeamScore   = int.Parse(f[2]),
                    ClearTimeMs = int.Parse(f[3]),
                    Attempts    = int.Parse(f[4]),
                });
            }
            return list;
        }

        /// <summary>
        /// Redis 가 비어 있으면 MySQL 로 채우기 (서버 시작 · Redis 재연결 때)
        ///
        /// Redis 를 재시작하면 데이터가 날아갈 수 있습니다. 원본은 MySQL 에 있으니 다시 부으면 됩니다.
        /// "채운 적 있음" 표시(maze:rank:built)가 없을 때만 채웁니다.
        /// </summary>
        public static async Task EnsureFilledAsync(string why)
        {
            if (!RedisCache.IsAvailable || !Db.IsAvailable) return;
            try
            {
                if (await RedisCache.Db0.KeyExistsAsync("maze:rank:built")) return;
                int n = await RebuildAsync();
                Console.WriteLine($"[랭킹] {why} — Redis 가 비어 있어 MySQL 에서 {n}판을 채웠습니다");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[랭킹] Redis 채우기 실패 ({why}) : {ex.Message}");
            }
        }

        /// <summary>전부 지우고 MySQL 의 v_rankings 로 다시 채우기</summary>
        public static async Task<int> RebuildAsync()
        {
            if (!RedisCache.IsAvailable || !Db.IsAvailable)
            {
                Console.WriteLine("  Redis 와 MySQL 이 둘 다 연결되어 있어야 합니다.");
                return 0;
            }

            IDatabase db = RedisCache.Db0;
            foreach (Stage s in StageCatalog.All) await db.KeyDeleteAsync(RankKey(s.Id));

            List<ClearRecord> all = await RankingRepository.AllAsync();
            foreach (ClearRecord r in all) await AddAsync(r);

            await db.StringSetAsync("maze:rank:built", DateTime.Now.ToString("s"));
            Console.WriteLine($"  [랭킹] MySQL 에서 {all.Count}판을 Redis 에 다시 채웠습니다");
            return all.Count;
        }
    }

    /// <summary>
    /// 랭킹을 어디서 읽을지 정하는 곳 — Redis 먼저, 안 되면 MySQL (9주차와 같은 순서)
    /// </summary>
    public static class RankingService
    {
        /// <summary>"순위,닉1,닉2,팀점수,ms,시도|..." 와 출처</summary>
        public static async Task<(string Board, string Source)> TopBoardAsync(int stageId, int count)
        {
            if (RedisCache.IsAvailable)
            {
                try
                {
                    return (ToBoard(await RankingCache.TopAsync(stageId, count)), "Redis");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[랭킹] Redis 에서 읽지 못함 — MySQL 로 : {ex.Message}");
                }
            }
            return await TopBoardFromDbAsync(stageId, count);
        }

        public static async Task<(string Board, string Source)> TopBoardFromDbAsync(int stageId, int count)
        {
            if (!Db.IsAvailable) return ("", "DB 없음");
            try
            {
                return (ToBoard(await RankingRepository.TopAsync(stageId, count)), "MySQL");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[랭킹] MySQL 에서 읽지 못함 : {ex.Message}");
                return ("", "읽기 실패");
            }
        }

        /// <summary>방금 저장된 판의 순위 (Redis 먼저, 안 되면 MySQL)</summary>
        public static async Task<(int Rank, int Total)> RankOfAsync(int stageId, long matchId)
        {
            if (RedisCache.IsAvailable)
            {
                try { return await RankingCache.RankOfAsync(stageId, matchId); }
                catch (Exception) { /* MySQL 로 */ }
            }
            if (Db.IsAvailable)
            {
                try { return await RankingRepository.RankOfAsync(stageId, matchId); }
                catch (Exception) { }
            }
            return (0, 0);
        }

        private static string ToBoard(List<ClearRecord> list)
        {
            var parts = new List<string>();
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                parts.Add($"{i + 1},{r.Nick1},{r.Nick2},{r.TeamScore},{r.ClearTimeMs},{r.Attempts}");
            }
            return string.Join("|", parts);
        }
    }
}
