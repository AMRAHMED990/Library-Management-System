using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Library_Manegement_System
{
    public sealed class MemberAnalysis
    {
        public int MemberID;
        public string Member;
        public int TotalLoans;
        public int OnLoan;
        public int LateReturns;
        public int OverdueNow;
        public decimal AccruedFine;   // overdue books not returned yet: days late x fine per day
        public decimal UnpaidFines;   // fines already recorded and not paid
        public decimal TotalOwed { get { return AccruedFine + UnpaidFines; } }
        public string Standing;
    }

    public sealed class AnalysisProgress
    {
        public int Done;
        public int Total;
        public int Percent;
        public decimal TotalOwedSoFar;
        public string Message;
        public MemberAnalysis Latest;   // the member that was just finished (null for the first report)
    }

    /// <summary>
    /// Analyses every member's loans and fines using several worker Tasks at the same time.
    /// The workers share a queue of members and a results list, so those shared resources
    /// are protected with a lock. Progress goes back to the window through IProgress,
    /// and the whole run can be cancelled with a CancellationToken.
    /// </summary>
    public sealed class FineAnalyzer
    {
        private sealed class MemberRef
        {
            public int Id;
            public string Name;
        }

        // ---- shared state: only touch it inside lock (sync) ----
        private readonly object sync = new object();
        private Queue<MemberRef> pending = new Queue<MemberRef>();
        private List<MemberAnalysis> results = new List<MemberAnalysis>();
        private int done;
        private int total;
        private decimal totalOwed;

        private const string MemberSql = @"
            SELECT
              (SELECT COUNT(*) FROM issue WHERE MemberID = @id) AS TotalLoans,
              (SELECT COUNT(*) FROM issue WHERE MemberID = @id AND Return_Date IS NULL) AS OnLoan,
              (SELECT COUNT(*) FROM issue WHERE MemberID = @id AND Return_Date > Due_Date) AS LateReturns,
              (SELECT COUNT(*) FROM issue WHERE MemberID = @id AND Return_Date IS NULL
                                           AND Due_Date < CAST(GETDATE() AS date)) AS OverdueNow,
              (SELECT ISNULL(SUM(DATEDIFF(DAY, Due_Date, CAST(GETDATE() AS date))), 0) FROM issue
                WHERE MemberID = @id AND Return_Date IS NULL AND Due_Date < CAST(GETDATE() AS date)) AS OverdueDays,
              (SELECT ISNULL(SUM(f.Amount), 0) FROM fine f JOIN issue i ON i.IssueID = f.IssueID
                WHERE i.MemberID = @id AND f.Paid = 0) AS UnpaidFines";

        /// <summary>
        /// Runs the analysis. Throws OperationCanceledException when cancelled, or the first real error.
        /// delayMs is an optional pause per member (0 = full speed) so a small database can still be watched and cancelled.
        /// </summary>
        public async Task<List<MemberAnalysis>> RunAsync(int workers, int delayMs, IProgress<AnalysisProgress> progress, CancellationToken token)
        {
            if (workers < 1) workers = 1;

            DataTable members = await Db.GetTableAsync(token, "SELECT MemberID, Member_Name FROM members ORDER BY MemberID");

            lock (sync)
            {
                pending = new Queue<MemberRef>();
                foreach (DataRow row in members.Rows)
                    pending.Enqueue(new MemberRef { Id = Convert.ToInt32(row["MemberID"]), Name = row["Member_Name"].ToString() });
                results = new List<MemberAnalysis>();
                done = 0;
                total = pending.Count;
                totalOwed = 0;
            }

            int d0, t0; decimal o0;
            int count = Snapshot(out d0, out t0, out o0);
            Report(progress, null, "Starting " + workers + " worker(s) for " + count + " member(s)...");
            if (count == 0) return new List<MemberAnalysis>();

            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task[] tasks = new Task[workers];
                for (int i = 0; i < workers; i++)
                {
                    int workerId = i + 1;
                    tasks[i] = Task.Run(() => WorkerAsync(workerId, delayMs, progress, linked));
                }

                try
                {
                    await Task.WhenAll(tasks);
                }
                catch
                {
                    // WhenAll reports the first exception in task order; prefer the real failure over a cancellation
                    Exception real = tasks.Where(t => t.IsFaulted).Select(t => t.Exception.InnerException).FirstOrDefault();
                    if (real != null) ExceptionDispatchInfo.Capture(real).Throw();
                    throw;
                }
            }

            lock (sync)
            {
                return results.OrderByDescending(r => r.TotalOwed).ThenBy(r => r.Member).ToList();
            }
        }

        private async Task WorkerAsync(int workerId, int delayMs, IProgress<AnalysisProgress> progress, CancellationTokenSource linked)
        {
            CancellationToken token = linked.Token;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    MemberRef member;
                    lock (sync)
                    {
                        if (pending.Count == 0) return;   // nothing left for this worker
                        member = pending.Dequeue();
                    }

                    if (delayMs > 0) await Task.Delay(delayMs, token);

                    MemberAnalysis analysis = await AnalyzeAsync(member, token);

                    lock (sync)
                    {
                        results.Add(analysis);
                        done++;
                        totalOwed += analysis.TotalOwed;
                    }
                    Report(progress, analysis, "Worker " + workerId + " finished " + analysis.Member);
                }
            }
            catch (OperationCanceledException)
            {
                throw;   // a normal stop requested by the user (or by another worker's failure)
            }
            catch (Exception ex)
            {
                AppLog.Error("Fine analysis worker " + workerId + " failed", ex);
                linked.Cancel();   // one worker failed: stop the others
                throw;
            }
        }

        private static async Task<MemberAnalysis> AnalyzeAsync(MemberRef member, CancellationToken token)
        {
            DataTable t = await Db.GetTableAsync(token, MemberSql, new SqlParameter("@id", member.Id));
            DataRow r = t.Rows[0];

            MemberAnalysis a = new MemberAnalysis();
            a.MemberID = member.Id;
            a.Member = member.Name;
            a.TotalLoans = Convert.ToInt32(r["TotalLoans"]);
            a.OnLoan = Convert.ToInt32(r["OnLoan"]);
            a.LateReturns = Convert.ToInt32(r["LateReturns"]);
            a.OverdueNow = Convert.ToInt32(r["OverdueNow"]);
            a.AccruedFine = Convert.ToInt32(r["OverdueDays"]) * LibraryRules.FinePerDay;
            a.UnpaidFines = Convert.ToDecimal(r["UnpaidFines"]);
            a.Standing = a.TotalOwed == 0 ? "Good standing" : (a.TotalOwed <= 50 ? "Owes fines" : "Needs follow-up");
            return a;
        }

        private int Snapshot(out int doneNow, out int totalNow, out decimal owedNow)
        {
            lock (sync)
            {
                doneNow = done;
                totalNow = total;
                owedNow = totalOwed;
                return total;
            }
        }

        private void Report(IProgress<AnalysisProgress> progress, MemberAnalysis latest, string message)
        {
            if (progress == null) return;

            int doneNow, totalNow;
            decimal owedNow;
            Snapshot(out doneNow, out totalNow, out owedNow);

            progress.Report(new AnalysisProgress
            {
                Done = doneNow,
                Total = totalNow,
                Percent = totalNow == 0 ? 100 : doneNow * 100 / totalNow,
                TotalOwedSoFar = owedNow,
                Message = message,
                Latest = latest
            });
        }
    }
}
