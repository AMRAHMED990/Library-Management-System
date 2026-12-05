using System;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Library_Manegement_System
{
    /// <summary>
    /// Member fine analysis: a long-running operation that runs on background worker Tasks,
    /// reports real progress (ProgressBar + status + percentage) through IProgress,
    /// and can be cancelled at any time. The rest of the application stays usable meanwhile.
    /// </summary>
    public partial class FineAnalysisPage : UserControl
    {
        private readonly FineAnalyzer analyzer = new FineAnalyzer();
        private readonly DataTable resultTable = new DataTable("Analysis");
        private CancellationTokenSource cts;          // not null while an analysis is running (UI thread only)
        private bool pageClosed;


        public FineAnalysisPage()
        {
            InitializeComponent();
            Theme.StyleGrid(dgvResults);

            resultTable.Columns.Add("Member", typeof(string));
            resultTable.Columns.Add("Total_Loans", typeof(int));
            resultTable.Columns.Add("On_Loan", typeof(int));
            resultTable.Columns.Add("Late_Returns", typeof(int));
            resultTable.Columns.Add("Overdue_Now", typeof(int));
            resultTable.Columns.Add("Accrued_Fine", typeof(decimal));
            resultTable.Columns.Add("Unpaid_Fines", typeof(decimal));
            resultTable.Columns.Add("Total_Owed", typeof(decimal));
            resultTable.Columns.Add("Standing", typeof(string));
            dgvResults.DataSource = resultTable;

            // leaving the page while the analysis runs stops it, so no worker is left behind
            Disposed += (s, e) =>
            {
                pageClosed = true;
                if (cts != null) cts.Cancel();
            };

            SetRunning(false);
            SetState("Ready", Theme.Muted);
        }

        // ------------------------------------------------------------------ run / cancel

        private async void btnStart_Click(object sender, EventArgs e)
        {
            if (cts != null) return;   // already running

            cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            Stopwatch watch = Stopwatch.StartNew();

            resultTable.Clear();
            progressBar.Value = 0;
            lblPercent.Text = "0 %";
            lblDetail.Text = "";
            lblSummary.Text = "Working...";
            SetRunning(true);
            SetState("In progress", Theme.Brass);
            AppLog.Info("Fine analysis started (" + numWorkers.Value + " workers)");

            // Progress<T> was created here, on the UI thread, so OnProgress always runs on the UI thread
            Progress<AnalysisProgress> progress = new Progress<AnalysisProgress>(OnProgress);
            try
            {
                var results = await analyzer.RunAsync((int)numWorkers.Value, (int)numDelay.Value, progress, token);
                watch.Stop();
                if (pageClosed) return;

                SortResults();
                progressBar.Value = 100;
                lblPercent.Text = "100 %";
                SetState("Completed", Theme.Green);
                lblSummary.Text = results.Count + " member(s) analysed in " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0")
                    + " s     Total owed: " + SumOwed().ToString("N2") + " EGP";
                AppLog.Info("Fine analysis completed: " + results.Count + " members");
            }
            catch (OperationCanceledException)
            {
                // the user pressed Cancel (or left the page): this is not an error
                AppLog.Info("Fine analysis cancelled");
                if (!pageClosed)
                {
                    SortResults();
                    SetState("Cancelled", Theme.Brass);
                    lblSummary.Text = "Cancelled after " + resultTable.Rows.Count + " member(s). You can start it again.";
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Fine analysis failed", ex);
                if (!pageClosed)
                {
                    SetState("Failed", Theme.Red);
                    lblSummary.Text = "The analysis failed: " + ErrorHelper.GetMessage(ex);
                    ErrorHelper.Show(ex);
                }
            }
            finally
            {
                // always give the controls back, whatever happened
                cts.Dispose();
                cts = null;
                if (!pageClosed) SetRunning(false);
            }
        }

        private void btnCancel_Click(object sender, EventArgs e)
        {
            if (cts == null) return;
            btnCancel.Enabled = false;
            SetState("Cancelling...", Theme.Brass);
            cts.Cancel();
        }

        private async void btnExport_Click(object sender, EventArgs e)
        {
            if (resultTable.Rows.Count == 0)
            {
                MessageBox.Show("There is nothing to export yet. Run the analysis first.", "Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string path;
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Filter = "CSV file (*.csv)|*.csv";
                dialog.FileName = "Member fine analysis.csv";
                if (dialog.ShowDialog() != DialogResult.OK) return;
                path = dialog.FileName;
            }

            btnExport.Enabled = false;
            try
            {
                DataTable copy = resultTable.DefaultView.ToTable();   // a snapshot, so the file is written off the UI thread
                await Task.Run(() => ReportsPage.WriteCsv(copy, path));
                MessageBox.Show("Saved to " + path, "Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                AppLog.Error("CSV export failed", ex);
                MessageBox.Show("The file could not be written: " + ex.Message, "Export", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                ErrorHelper.Show(ex);
            }
            finally
            {
                if (!pageClosed) btnExport.Enabled = cts == null && resultTable.Rows.Count > 0;
            }
        }

        // ------------------------------------------------------------------ progress (runs on the UI thread)

        private void OnProgress(AnalysisProgress p)
        {
            if (pageClosed || IsDisposed) return;

            progressBar.Value = Math.Max(0, Math.Min(100, p.Percent));
            lblPercent.Text = p.Percent + " %";
            lblDetail.Text = p.Done + " of " + p.Total + "   -   " + p.Message;

            MemberAnalysis m = p.Latest;
            if (m != null)
            {
                resultTable.Rows.Add(m.Member, m.TotalLoans, m.OnLoan, m.LateReturns, m.OverdueNow,
                    m.AccruedFine, m.UnpaidFines, m.TotalOwed, m.Standing);
                lblSummary.Text = "Analysed " + p.Done + " of " + p.Total + "     Total owed so far: " + p.TotalOwedSoFar.ToString("N2") + " EGP";
            }
        }

        // ------------------------------------------------------------------ helpers

        private void SetRunning(bool running)
        {
            numWorkers.Enabled = !running;
            numDelay.Enabled = !running;
            btnStart.Enabled = !running;
            btnCancel.Enabled = running;
            btnExport.Enabled = !running && resultTable.Rows.Count > 0;
        }

        private void SetState(string text, Color color)
        {
            lblState.Text = "Status:  " + text;
            lblState.ForeColor = color;
        }

        private void SortResults()
        {
            resultTable.DefaultView.Sort = "Total_Owed DESC, Member ASC";
        }

        private decimal SumOwed()
        {
            decimal sum = 0;
            foreach (DataRow row in resultTable.Rows) sum += (decimal)row["Total_Owed"];
            return sum;
        }

        private void dgvResults_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            string column = dgvResults.Columns[e.ColumnIndex].Name;
            if (e.Value == null) return;

            if (column == "Accrued_Fine" || column == "Unpaid_Fines" || column == "Total_Owed")
                e.CellStyle.Format = "N2";

            if (column == "Standing")
            {
                string text = e.Value.ToString();
                e.CellStyle.ForeColor = text == "Good standing" ? Theme.Green : (text == "Owes fines" ? Theme.Brass : Theme.Red);
            }
        }
    }
}
