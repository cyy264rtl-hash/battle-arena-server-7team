using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;

namespace BattleArenaServer
{
    /// <summary>
    /// DB 의 matches.id 를 받아 두는 상자
    ///
    /// 판이 시작될 때 저장 큐가 matches 에 PLAYING 으로 한 줄 넣고 id 를 여기 적습니다.
    /// 판이 끝날 때 같은 상자를 보고 그 줄을 CLEAR / ABANDON 으로 고칩니다.
    /// 저장 큐 작업자가 하나라서 "시작 저장" 이 항상 "끝 저장" 보다 먼저 끝납니다.
    /// </summary>
    public class MatchHandle
    {
        public long DbId;
    }

    /// <summary>판 결과 중 한 사람 몫 (match_results 한 줄)</summary>
    public class MatchEntry
    {
        public int    PlayerId  { get; set; }   // ★ DB 의 players.id (0 이면 DB 없이 들어온 사람)
        public int    SessionId { get; set; }   // 접속 번호 (순위를 알려 줄 때 씀)
        public string Nickname  { get; set; } = "";
        public int    Coins     { get; set; }
        public int    Deaths    { get; set; }
        public int    Score     { get; set; }
    }

    /// <summary>코인 획득 한 건 (item_pickups 한 줄 · 실패한 시도 것도 남김)</summary>
    public class PickupRow
    {
        public int      PlayerDbId;
        public int      ItemTypeId;
        public int      AttemptNo;
        public int      X;
        public int      Y;
        public DateTime PickedAt;
    }

    /// <summary>
    /// [10주차] 판 안에서 일어난 일 하나 (MongoDB 판 로그로 저장. MySQL 에는 안 넣음)
    ///
    ///   종류마다 필요한 칸이 다릅니다.
    ///     pickup  : 누가 · 무엇을(coin / big_coin) · 몇 점 · 어디서
    ///     death   : 누가 · 어디서 · 몇 번째 시도에서 · 무엇에 (장애물 / 움직이는 장애물)
    ///     restart : 몇 번째 시도가 시작됐나
    ///     arrive  : 누가 종점에 왔나
    ///     clear · abandon : 판이 어떻게 끝났나
    ///   안 쓰는 칸은 null — MongoDB 문서에는 아예 안 들어갑니다(BsonIgnoreIfNull).
    /// </summary>
    public class RoundEvent
    {
        public double  T       { get; set; }          // 판 시작부터 몇 초
        public string  Type    { get; set; } = "";
        public string? Who     { get; set; }
        public string? Item    { get; set; }
        public int?    Points  { get; set; }
        public int?    X       { get; set; }
        public int?    Y       { get; set; }
        public int?    Attempt { get; set; }
        public string? Cause   { get; set; }
    }

    /// <summary>판 하나 (matches 한 줄 + match_results 두 줄 + item_pickups 여러 줄)</summary>
    public class MatchRecord
    {
        public MatchHandle      Handle      { get; set; } = new MatchHandle();
        public int              StageId     { get; set; }
        public string           StageName   { get; set; } = "";
        public string           RoomCode    { get; set; } = "";
        public string           Status      { get; set; } = "";   // CLEAR / ABANDON
        public int              Attempts    { get; set; }
        public DateTime         StartedAt   { get; set; }
        public DateTime         EndedAt     { get; set; }
        public int?             ClearTimeMs { get; set; }
        public int              TeamScore   { get; set; }
        public List<MatchEntry> Entries     { get; set; } = new();
        public List<PickupRow>  Pickups     { get; set; } = new();
        public List<RoundEvent> Events      { get; set; } = new();
    }

    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  판 저장 (8주차 TODO 5 를 미로 탈출 테이블에 맞게 고친 것)
    ///
    ///    판 시작   INSERT matches (status = PLAYING)
    ///    판 끝     ┌ UPDATE matches   (CLEAR / ABANDON · 시간 · 점수)
    ///              ├ INSERT match_results  사람 수만큼
    ///              └ INSERT item_pickups   먹은 코인 수만큼
    ///              → 트랜잭션 하나. 전부 되거나, 전부 안 되거나.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class MatchRepository
    {
        public static async Task<long> InsertStartAsync(int stageId, string roomCode, DateTime startedAt)
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand(
                "INSERT INTO matches (stage_id, room_code, status, attempt_count, started_at) " +
                "VALUES (@s, @c, 'PLAYING', 1, @t)", conn);
            cmd.Parameters.AddWithValue("@s", stageId);
            cmd.Parameters.AddWithValue("@c", roomCode);
            cmd.Parameters.AddWithValue("@t", startedAt);
            await cmd.ExecuteNonQueryAsync();
            return cmd.LastInsertedId;
        }

        public static async Task<long> FinishAsync(MatchRecord m)
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using MySqlTransaction tx = await conn.BeginTransactionAsync();

            try
            {
                long matchId = m.Handle.DbId;

                // 시작 저장이 실패했던 판이면 여기서 한 줄 만듭니다
                if (matchId == 0)
                {
                    await using var insert = new MySqlCommand(
                        "INSERT INTO matches (stage_id, room_code, status, attempt_count, started_at) " +
                        "VALUES (@s, @c, 'PLAYING', 1, @t)", conn, tx);
                    insert.Parameters.AddWithValue("@s", m.StageId);
                    insert.Parameters.AddWithValue("@c", m.RoomCode);
                    insert.Parameters.AddWithValue("@t", m.StartedAt);
                    await insert.ExecuteNonQueryAsync();
                    matchId = insert.LastInsertedId;
                }

                // ① 판
                await using (var update = new MySqlCommand(
                    "UPDATE matches SET status = @st, attempt_count = @a, ended_at = @e, " +
                    "  clear_time_ms = @ms, team_score = @ts " +
                    "WHERE id = @id", conn, tx))
                {
                    update.Parameters.AddWithValue("@st", m.Status);
                    update.Parameters.AddWithValue("@a",  m.Attempts);
                    update.Parameters.AddWithValue("@e",  m.EndedAt);
                    update.Parameters.AddWithValue("@ms", (object?)m.ClearTimeMs ?? DBNull.Value);
                    update.Parameters.AddWithValue("@ts", m.TeamScore);
                    update.Parameters.AddWithValue("@id", matchId);
                    await update.ExecuteNonQueryAsync();
                }

                // ② 사람별 기록 (DB 없이 들어온 사람은 players 에 없으니 건너뜀)
                var saved = new HashSet<int>();
                foreach (MatchEntry e in m.Entries)
                {
                    if (e.PlayerId == 0) continue;

                    await using var insert = new MySqlCommand(
                        "INSERT INTO match_results (match_id, player_id, coins_collected, deaths_count, score) " +
                        "VALUES (@m, @p, @c, @d, @s)", conn, tx);
                    insert.Parameters.AddWithValue("@m", matchId);
                    insert.Parameters.AddWithValue("@p", e.PlayerId);
                    insert.Parameters.AddWithValue("@c", e.Coins);
                    insert.Parameters.AddWithValue("@d", e.Deaths);
                    insert.Parameters.AddWithValue("@s", e.Score);
                    await insert.ExecuteNonQueryAsync();
                    saved.Add(e.PlayerId);
                }

                // ③ 코인 획득 기록 (치트 조사용 · 실패한 시도 포함)
                foreach (PickupRow p in m.Pickups)
                {
                    if (!saved.Contains(p.PlayerDbId)) continue;

                    await using var insert = new MySqlCommand(
                        "INSERT INTO item_pickups (match_id, player_id, item_type_id, attempt_no, pos_x, pos_y, picked_at) " +
                        "VALUES (@m, @p, @t, @a, @x, @y, @at)", conn, tx);
                    insert.Parameters.AddWithValue("@m",  matchId);
                    insert.Parameters.AddWithValue("@p",  p.PlayerDbId);
                    insert.Parameters.AddWithValue("@t",  p.ItemTypeId);
                    insert.Parameters.AddWithValue("@a",  p.AttemptNo);
                    insert.Parameters.AddWithValue("@x",  p.X);
                    insert.Parameters.AddWithValue("@y",  p.Y);
                    insert.Parameters.AddWithValue("@at", p.PickedAt);
                    await insert.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
                m.Handle.DbId = matchId;
                return matchId;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;      // 저장 큐가 실패를 알고 다시 시도합니다
            }
        }
    }
}
