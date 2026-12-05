using System;
using System.Data;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Library_Manegement_System
{
    public partial class DashboardPage : UserControl
    {
        // ---- live monitor: a dedicated background thread that refreshes the numbers ----
        private const int MonitorSeconds = 15;
        private const string StatsSql = @"
            SELECT (SELECT COUNT(*) FROM books) AS Books,
                   (SELECT COUNT(*) FROM members) AS Members,
                   (SELECT COUNT(*) FROM issue WHERE Return_Date IS NULL) AS OnLoan,
                   (SELECT COUNT(*) FROM issue WHERE Return_Date IS NULL AND Due_Date < CAST(GETDATE() AS date)) AS Overdue,
                   (SELECT ISNULL(SUM(Amount), 0) FROM fine WHERE Paid = 0) AS UnpaidFines";

        private Thread monitorThread;
        private CancellationTokenSource monitorCts;
        private Label lblLive;

        public DashboardPage()
        {
            InitializeComponent();

            // small status line in the free strip between the cards and the panels
            lblLive = new Label
            {
                AutoSize = true,
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8.5F),
                Location = new Point(2, 102),
                Text = "Live monitor: starting..."
            };
            Controls.Add(lblLive);

            // leaving the page stops the monitor thread
            Disposed += (sender, e) => StopMonitor();
        }

        private async void DashboardPage_Load(object sender, EventArgs e)
        {
            Theme.StyleGrid(dgvOverdue);

            try
            {
                // all queries run at the same time, then we wait for all of them
                Task<object> books = Db.GetValueAsync("SELECT COUNT(*) FROM books");
                Task<object> students = Db.GetValueAsync("SELECT COUNT(*) FROM members");
                Task<object> onLoan = Db.GetValueAsync("SELECT COUNT(*) FROM issue WHERE Return_Date IS NULL");
                Task<object> overdue = Db.GetValueAsync(
                    "SELECT COUNT(*) FROM issue WHERE Return_Date IS NULL AND Due_Date < CAST(GETDATE() AS date)");
                Task<object> unpaidFines = Db.GetValueAsync("SELECT ISNULL(SUM(Amount), 0) FROM fine WHERE Paid = 0");
                Task<DataTable> perMonth = Db.GetTableAsync(
                    @"SELECT LEFT(DATENAME(MONTH, Issue_Date), 3) AS Month, COUNT(*) AS Loans
                      FROM issue
                      WHERE Issue_Date >= DATEADD(MONTH, -6, GETDATE())
                      GROUP BY YEAR(Issue_Date), MONTH(Issue_Date), DATENAME(MONTH, Issue_Date)
                      ORDER BY YEAR(Issue_Date), MONTH(Issue_Date)");
                Task<DataTable> overdueList = Db.GetTableAsync(
                    @"SELECT m.Member_Name AS Member, b.Book_Name AS Book,
                             DATEDIFF(DAY, i.Due_Date, GETDATE()) AS Days_Late
                      FROM issue i
                      JOIN members m ON m.MemberID = i.MemberID
                      JOIN books b ON b.BookID = i.BookID
                      WHERE i.Return_Date IS NULL AND i.Due_Date < CAST(GETDATE() AS date)
                      ORDER BY Days_Late DESC");

                await Task.WhenAll(books, students, onLoan, overdue, unpaidFines, perMonth, overdueList);

                lblBooksValue.Text = books.Result.ToString();
                lblStudentsValue.Text = students.Result.ToString();
                lblOnLoanValue.Text = onLoan.Result.ToString();
                lblOverdueValue.Text = overdue.Result.ToString();
                lblFinesValue.Text = Convert.ToDecimal(unpaidFines.Result).ToString("N0") + " EGP";
                dgvOverdue.DataSource = overdueList.Result;

                // one bar per month: the month name under it, the number of loans as its height
                DataTable months = perMonth.Result;
                string[] labels = new string[months.Rows.Count];
                int[] values = new int[months.Rows.Count];
                for (int i = 0; i < months.Rows.Count; i++)
                {
                    labels[i] = months.Rows[i]["Month"].ToString();
                    values[i] = Convert.ToInt32(months.Rows[i]["Loans"]);
                }
                chartLoans.SetData(labels, values);
            }
            catch (Exception ex)
            {
                ErrorHelper.Show(ex);
            }

            StartMonitor();
        }

        // ------------------------------------------------------------------ live monitor thread

        private void StartMonitor()
        {
            if (monitorThread != null) return;

            monitorCts = new CancellationTokenSource();
            CancellationTokenSource source = monitorCts;
            monitorThread = new Thread(() => MonitorLoop(source))
            {
                IsBackground = true,            // never keeps the program alive
                Name = "DashboardMonitor"
            };
            monitorThread.Start();
            lblLive.Text = "Live monitor: refreshes every " + MonitorSeconds + " seconds";
        }

        private void StopMonitor()
        {
            CancellationTokenSource source = monitorCts;
            if (source == null) return;
            try
            {
                source.Cancel();   // wakes the thread immediately; the thread disposes the source itself
            }
            catch (ObjectDisposedException ex)
            {
                AppLog.Error("Dashboard monitor was already stopped", ex);
            }
        }

        /// <summary>Runs on the monitor thread. It must not touch any control directly.</summary>
        private void MonitorLoop(CancellationTokenSource source)
        {
            CancellationToken token = source.Token;
            try
            {
                // WaitOne returns true when the page asks us to stop, false after the interval
                while (!token.WaitHandle.WaitOne(MonitorSeconds * 1000))
                {
                    try
                    {
                        DataTable t = Db.GetTable(StatsSql);   // blocking call is fine on our own thread
                        DataRow r = t.Rows[0];
                        PostStats(Convert.ToInt32(r["Books"]), Convert.ToInt32(r["Members"]), Convert.ToInt32(r["OnLoan"]),
                            Convert.ToInt32(r["Overdue"]), Convert.ToDecimal(r["UnpaidFines"]));
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("Dashboard monitor could not read the numbers", ex);
                        PostText("Live monitor: database not reachable, will try again");
                    }
                }
            }
            finally
            {
                source.Dispose();
                AppLog.Info("Dashboard monitor thread stopped");
            }
        }

        // ---- thread-safe hand-over to the UI thread: InvokeRequired + BeginInvoke ----

        private void PostStats(int books, int members, int onLoan, int overdue, decimal unpaidFines)
        {
            if (InvokeRequired)
            {
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(new Action(() => PostStats(books, members, onLoan, overdue, unpaidFines)));
                }
                catch (ObjectDisposedException ex)
                {
                    AppLog.Error("Dashboard closed while updating", ex);
                }
                catch (InvalidOperationException ex)
                {
                    AppLog.Error("Dashboard handle was destroyed while updating", ex);
                }
                return;
            }

            lblBooksValue.Text = books.ToString();
            lblStudentsValue.Text = members.ToString();
            lblOnLoanValue.Text = onLoan.ToString();
            lblOverdueValue.Text = overdue.ToString();
            lblFinesValue.Text = unpaidFines.ToString("N0") + " EGP";
            lblLive.Text = "Live monitor: updated at " + DateTime.Now.ToString("HH:mm:ss") + " (every " + MonitorSeconds + " s)";
        }

        private void PostText(string text)
        {
            if (InvokeRequired)
            {
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(new Action(() => PostText(text)));
                }
                catch (ObjectDisposedException ex)
                {
                    AppLog.Error("Dashboard closed while updating", ex);
                }
                catch (InvalidOperationException ex)
                {
                    AppLog.Error("Dashboard handle was destroyed while updating", ex);
                }
                return;
            }
            lblLive.Text = text;
        }
    }
}
