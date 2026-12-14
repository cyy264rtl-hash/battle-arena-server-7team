using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;

namespace BattleArenaServer
{
    /// <summary>클리어한 판 하나 (v_rankings 한 줄)</summary>
    public class ClearRecord
    {
        public int    StageId;
        public long   MatchId;
        public string Nick1 = "";
        public string Nick2 = "";
        public int    TeamScore;
        public int    ClearTimeMs;
        public int    Attempts;
    }

    /// <summary>
    /// 랭킹 — MySQL 에서 (원본)
    ///
    /// 정렬 기준 (README 3장)
    ///   1. 팀 점수 높은 순   2. 클리어 시간 짧은 순   3. 시도 횟수 적은 순
    ///
    /// Redis 가 살아 있으면 RankingCache 가 대신 답합니다 (9주차).
    /// </summary>
    public static class RankingRepository
    {
        private const string ORDER = "ORDER BY team_score DESC, clear_time_ms ASC, attempt_count ASC, match_id ASC";

        public static async Task<List<ClearRecord>> TopAsync(int stageId, int count)
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand(
                "SELECT stage_id, match_id, nick1, nick2, team_score, clear_time_ms, attempt_count " +
                $"FROM v_rankings WHERE stage_id = @s {ORDER} LIMIT @n", conn);
            cmd.Parameters.AddWithValue("@s", stageId);
            cmd.Parameters.AddWithValue("@n", count);
            return await ReadAsync(cmd);
        }

        /// <summary>Redis 를 다시 채울 때 (전 스테이지 전부)</summary>
        public static async Task<List<ClearRecord>> AllAsync()
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand(
                "SELECT stage_id, match_id, nick1, nick2, team_score, clear_time_ms, attempt_count FROM v_rankings", conn);
            return await ReadAsync(cmd);
        }

        /// <summary>이 판이 몇 위인지 (나보다 앞선 판 수 + 1) · 전체 몇 판인지</summary>
        public static async Task<(int Rank, int Total)> RankOfAsync(int stageId, long matchId)
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand(
                "SELECT " +
                "  (SELECT COUNT(*) FROM v_rankings r WHERE r.stage_id = me.stage_id AND ( " +
                "       r.team_score > me.team_score " +
                "    OR (r.team_score = me.team_score AND r.clear_time_ms < me.clear_time_ms) " +
                "    OR (r.team_score = me.team_score AND r.clear_time_ms = me.clear_time_ms AND r.attempt_count < me.attempt_count) " +
                "    OR (r.team_score = me.team_score AND r.clear_time_ms = me.clear_time_ms AND r.attempt_count = me.attempt_count AND r.match_id < me.match_id) " +
                "  )) + 1, " +
                "  (SELECT COUNT(*) FROM v_rankings r WHERE r.stage_id = me.stage_id) " +
                "FROM v_rankings me WHERE me.match_id = @m AND me.stage_id = @s", conn);
            cmd.Parameters.AddWithValue("@m", matchId);
            cmd.Parameters.AddWithValue("@s", stageId);

            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return (0, 0);
            return ((int)reader.GetInt64(0), (int)reader.GetInt64(1));
        }

        private static async Task<List<ClearRecord>> ReadAsync(MySqlCommand cmd)
        {
            var list = new List<ClearRecord>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new ClearRecord
                {
                    StageId     = reader.GetInt32(0),
                    MatchId     = reader.GetInt64(1),
                    Nick1       = reader.GetString(2),
                    Nick2       = reader.GetString(3),
                    TeamScore   = reader.GetInt32(4),
                    ClearTimeMs = reader.GetInt32(5),
                    Attempts    = reader.GetInt32(6),
                });
            }
            return list;
        }
    }
}
