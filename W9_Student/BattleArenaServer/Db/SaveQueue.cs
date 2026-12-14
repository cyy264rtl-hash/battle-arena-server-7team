using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace BattleArenaServer
{
    /// <summary>
    /// ═══════════════════════════════════════════════
    ///  저장 큐 — 게임 루프와 DB 를 떼어 놓는 곳 (8주차 그대로)
    ///
    ///    GameLoop / Room   "저장해 줘" 하고 넣기만 함    ← 1ms 도 안 걸림
    ///    SaveQueue         작업자 하나가 꺼내서 순서대로 저장
    ///
    ///  틱(33ms) 안에서 DB 를 기다리면 그동안 모든 방이 멈춥니다.
    ///  (8주차 --slowdb 시연)
    ///
    ///  ── 미로 탈출에서 일이 두 종류로 늘었습니다 ──
    ///
    ///    StartJob      판 시작   matches 에 PLAYING 한 줄 → id 를 MatchHandle 에
    ///    MatchRecord   판 끝     matches 갱신 + match_results + item_pickups (트랜잭션)
    ///                            → Redis 랭킹 → 순위 알림 → MongoDB 판 로그 (10주차)
    ///
    ///  작업자가 하나뿐이라 같은 판의 StartJob 이 항상 먼저 끝납니다.
    ///  그래서 끝 저장이 시작 저장의 id 를 안전하게 씁니다.
    /// ═══════════════════════════════════════════════
    /// </summary>
    public class SaveQueue
    {
        private const int MAX_TRY = 3;
        private const int RETRY_DELAY_MS = 2000;

        private class StartJob
        {
            public MatchHandle Handle = null!;
            public int         StageId;
            public string      RoomCode = "";
            public DateTime    StartedAt;
        }

        private readonly Channel<object> _channel = Channel.CreateUnbounded<object>();

        private int  _pending;
        private long _saved;
        private long _failed;

        public int  Pending => Volatile.Read(ref _pending);
        public long Saved   => Interlocked.Read(ref _saved);
        public long Failed  => Interlocked.Read(ref _failed);

        /// <summary>판 시작 (GameLoop 가 방을 만들 때)</summary>
        public void EnqueueStart(Room room)
        {
            Interlocked.Increment(ref _pending);
            _channel.Writer.TryWrite(new StartJob
            {
                Handle    = room.Handle,
                StageId   = room.Stage.Id,
                RoomCode  = room.Code,
                StartedAt = room.StartedAt,
            });
        }

        /// <summary>판 끝 (클리어 · 이탈)</summary>
        public void Enqueue(MatchRecord match)
        {
            Interlocked.Increment(ref _pending);
            _channel.Writer.TryWrite(match);
        }

        /// <summary>작업자 — 서버 시작 때 한 번 띄워 두면 계속 돕니다</summary>
        public async Task RunAsync()
        {
            await foreach (object job in _channel.Reader.ReadAllAsync())
            {
                // ★ 예외가 밖으로 새면 작업자가 조용히 죽고 그 뒤로 아무것도 저장되지 않습니다
                try
                {
                    if (job is StartJob start)      await SaveStartAsync(start);
                    else if (job is MatchRecord m)  await SaveEndAsync(m);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[저장] 예상 못 한 에러 : {ex.Message}");
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }

        private static async Task SaveStartAsync(StartJob job)
        {
            if (!Db.IsAvailable) return;
            try
            {
                job.Handle.DbId = await MatchRepository.InsertStartAsync(job.StageId, job.RoomCode, job.StartedAt);
            }
            catch (Exception ex)
            {
                // 여기서 실패해도 괜찮습니다. 끝 저장이 matches 줄을 새로 만듭니다.
                Console.WriteLine($"[저장] 판 시작 기록 실패 (방 {job.RoomCode}) : {ex.Message}");
            }
        }

        private async Task SaveEndAsync(MatchRecord m)
        {
            bool ok = false;

            if (Db.IsAvailable)
            {
                for (int attempt = 1; attempt <= MAX_TRY && !ok; attempt++)
                {
                    try
                    {
                        long id = await MatchRepository.FinishAsync(m);

                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"[저장] 방 {m.RoomCode} {m.Status} → matches.id {id} " +
                                          $"(코인 기록 {m.Pickups.Count}건)");
                        Console.ResetColor();

                        Interlocked.Increment(ref _saved);
                        ok = true;
                    }
                    catch (Exception ex)
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine($"[저장] 방 {m.RoomCode} 실패 ({attempt}/{MAX_TRY}) : {ex.Message}");
                        Console.ResetColor();
                        if (attempt < MAX_TRY) await Task.Delay(RETRY_DELAY_MS);
                    }
                }

                if (!ok)
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine($"[저장 실패] 방 {m.RoomCode} 판을 끝내 저장하지 못했습니다.");
                    Console.ResetColor();
                    Interlocked.Increment(ref _failed);
                }
            }

            // ── MySQL(원본) 저장이 끝난 "뒤에" 랭킹 · 순위 알림 (9주차와 같은 순서) ──
            if (m.Status == "CLEAR") await UpdateRankingAsync(m, ok);

            // ── 10주차 : 판 로그를 MongoDB 에 (matches.id 로 두 DB 를 잇습니다) ──
            if (ok) await SaveLogAsync(m, m.Handle.DbId);
        }

        /// <summary>
        /// [10주차 TODO 5] 판 로그를 MongoDB 에 저장
        ///
        /// ★ 판 결과(누가 몇 점)의 원본은 MySQL, 판 안의 사건(언제 어디서 죽었나)의 원본은 MongoDB.
        ///   잃어도 게임 · 랭킹 · 판 결과는 멀쩡합니다 — 그래서 실패해도 로그만 남기고 넘어갑니다.
        /// ★ 예외는 이 함수 안에서 다 잡는다 (밖으로 새면 "저장 실패" 로 착각)
        /// </summary>
        private static async Task SaveLogAsync(MatchRecord m, long matchId)
        {
            if (!MongoStore.IsAvailable) return;

            try
            {
                MatchLog log = MatchLog.From(m, matchId);
                await MatchLogRepository.InsertAsync(log);
                Console.WriteLine($"[로그] 방 {m.RoomCode} → MongoDB (사건 {log.Events.Count}개 · _id {log.Id})");
            }
            catch (MongoDB.Driver.MongoWriteException ex) when (ex.WriteError.Category == MongoDB.Driver.ServerErrorCategory.DuplicateKey)
            {
                // 같은 match_id 가 이미 있음 — 8주차 1062 와 같은 상황. 이미 저장된 것이니 넘어갑니다.
                Console.WriteLine($"[로그] 판 로그는 이미 있습니다 (match_id {matchId} · 11000)");
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[로그] MongoDB 저장 실패 (판 결과는 MySQL 에 저장됨) : {ex.GetType().Name}");
                Console.ResetColor();
            }
        }

        /// <summary>
        /// Redis 에 넣고, 두 사람에게 순위를 알려 줍니다.
        /// 여기서 실패해도 "저장 실패" 가 아닙니다. 판은 이미 MySQL 에 있고 랭킹만 늦습니다.
        /// </summary>
        private static async Task UpdateRankingAsync(MatchRecord m, bool savedToMySql)
        {
            int rank = 0, total = 0;

            // 두 사람 다 DB 에 있어야 v_rankings 에 나옵니다 (손님이 섞이면 랭킹 제외)
            bool rankable = savedToMySql && m.Entries.TrueForAll(e => e.PlayerId != 0);

            if (rankable)
            {
                try
                {
                    if (RedisCache.IsAvailable)
                    {
                        await RankingCache.AddAsync(new ClearRecord
                        {
                            StageId     = m.StageId,
                            MatchId     = m.Handle.DbId,
                            Nick1       = string.CompareOrdinal(m.Entries[0].Nickname, m.Entries[1].Nickname) <= 0 ? m.Entries[0].Nickname : m.Entries[1].Nickname,
                            Nick2       = string.CompareOrdinal(m.Entries[0].Nickname, m.Entries[1].Nickname) <= 0 ? m.Entries[1].Nickname : m.Entries[0].Nickname,
                            TeamScore   = m.TeamScore,
                            ClearTimeMs = m.ClearTimeMs ?? 0,
                            Attempts    = m.Attempts,
                        });
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[랭킹] Redis 갱신 실패 (판은 저장됨) : {ex.Message}");
                }

                (rank, total) = await RankingService.RankOfAsync(m.StageId, m.Handle.DbId);
                Console.WriteLine($"[랭킹] {m.StageName} — 방 {m.RoomCode} {rank}위 / {total}팀");
            }

            foreach (MatchEntry e in m.Entries)
            {
                ClientSession? s = GameServer.Instance.FindSession(e.SessionId);
                if (s == null) continue;
                _ = s.SendAsync(new ClearRankPacket { StageId = m.StageId, Rank = rank, Total = total });
            }
        }
    }
}
