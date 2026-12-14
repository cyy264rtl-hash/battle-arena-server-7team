using System;
using System.Threading.Tasks;
using MySqlConnector;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  players 테이블 — 접속 기록
    ///
    ///  미로 탈출은 회원가입이 없습니다. 닉네임은 이번 접속에만 씁니다 (README 4장).
    ///  그래서 players 한 줄 = "누가 언제 들어와서 언제 나갔나" 입니다.
    ///  left_at 이 NULL 이면 지금 접속 중입니다.
    ///
    ///  ★ SQL 에 값을 붙이지 않고 @파라미터로 넘깁니다 (8주차 SQL 인젝션 시연)
    /// ═══════════════════════════════════════════════
    /// </summary>
    public static class PlayerRepository
    {
        /// <summary>입장 — players 에 한 줄 넣고 그 id 를 돌려줍니다</summary>
        public static async Task<int> JoinAsync(string nickname, string ip)
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand(
                "INSERT INTO players (nickname, ip, joined_at) VALUES (@n, @ip, NOW())", conn);
            cmd.Parameters.AddWithValue("@n",  nickname);
            cmd.Parameters.AddWithValue("@ip", ip);
            await cmd.ExecuteNonQueryAsync();
            return (int)cmd.LastInsertedId;
        }

        /// <summary>퇴장 — left_at 기록. 실패해도 게임에는 상관없어서 예외를 삼킵니다.</summary>
        public static async Task LeaveSafeAsync(int playerId)
        {
            try
            {
                await using MySqlConnection conn = await Db.OpenAsync();
                await using var cmd = new MySqlCommand(
                    "UPDATE players SET left_at = NOW() WHERE id = @id AND left_at IS NULL", conn);
                cmd.Parameters.AddWithValue("@id", playerId);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DB] 퇴장 기록 실패 (players.id {playerId}) : {ex.Message}");
            }
        }

        /// <summary>
        /// 서버가 비정상 종료됐다가 다시 켜졌을 때 (README 8장 마지막 줄)
        ///
        ///   left_at 이 비어 있는 players  → 지금 접속 중일 리가 없으니 나간 것으로
        ///   status = PLAYING 인 matches   → 끝나지 못한 판이니 ABANDON 으로
        /// </summary>
        public static async Task CleanupAfterCrashAsync()
        {
            try
            {
                await using MySqlConnection conn = await Db.OpenAsync();

                await using var p = new MySqlCommand(
                    "UPDATE players SET left_at = NOW() WHERE left_at IS NULL", conn);
                int players = await p.ExecuteNonQueryAsync();

                await using var m = new MySqlCommand(
                    "UPDATE matches SET status = 'ABANDON', ended_at = NOW() WHERE status = 'PLAYING'", conn);
                int matches = await m.ExecuteNonQueryAsync();

                if (players + matches > 0)
                    Console.WriteLine($"[DB] 지난번 종료 정리 — 접속 기록 {players}줄 · 끝나지 못한 판 {matches}개 → ABANDON");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DB] 지난번 종료 정리 실패 : {ex.Message}");
            }
        }
    }
}
