using System;
using System.Drawing;
using System.Windows.Forms;

namespace Library_Manegement_System
{
    public partial class MainForm : Form
    {
        public bool SignedOut { get; private set; }

        public MainForm(string userName) : this(userName, CurrentUser.Role)
        {
        }

        public MainForm(string userName, string role)
        {
            InitializeComponent();
            CurrentUser.FullName = userName;
            CurrentUser.Role = role ?? "Admin";

            string roleBadge = CurrentUser.IsSubadmin ? "Subadmin" : "Admin";
            lblUser.Text = "Signed in as " + userName + " (" + roleBadge + ")  ·  " + DateTime.Today.ToString("dd MMM yyyy");
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            // Configure role privileges
            if (CurrentUser.IsSubadmin)
            {
                btnLibrarians.Visible = false;
            }

            btnStudents.Text = "Members";

            // sidebar entries for the multithreading and network features (placed under the existing buttons)
            int nextTop = btnLibrarians.Visible ? btnLibrarians.Bottom + 2 : btnLibrarians.Top;
            Button btnAnalysis = CreateMenuButton("Fine analysis", nextTop);
            btnAnalysis.Click += (s, ev) => ShowPage(new FineAnalysisPage(), "Member fine analysis", btnAnalysis);
            Button btnNetwork = CreateMenuButton("Network", nextTop + 48);
            btnNetwork.Click += (s, ev) => ShowPage(new NetworkPage(), "Network", btnNetwork);
            pnlSidebar.Controls.Add(btnAnalysis);
            pnlSidebar.Controls.Add(btnNetwork);

            ShowPage(new DashboardPage(), "Dashboard", btnDashboard);
        }

        // same look as the buttons created in the designer
        private Button CreateMenuButton(string text, int top)
        {
            Button button = new Button();
            button.BackColor = Theme.Lamp;
            button.Cursor = Cursors.Hand;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Theme.LampActive;
            button.Font = new Font("Segoe UI Semibold", 10.5F);
            button.ForeColor = Theme.LampText;
            button.Location = new Point(0, top);
            button.Size = new Size(220, 46);
            button.Text = text;
            button.Padding = new Padding(24, 0, 0, 0);
            button.TextAlign = ContentAlignment.MiddleLeft;
            button.UseVisualStyleBackColor = false;
            return button;
        }

        private void ShowPage(UserControl page, string title, Button menuButton)
        {
            // close the old page first
            while (pnlContent.Controls.Count > 0)
                pnlContent.Controls[0].Dispose();

            page.Dock = DockStyle.Fill;
            pnlContent.Controls.Add(page);
            lblPageTitle.Text = title;

            foreach (Control control in pnlSidebar.Controls)
            {
                Button button = control as Button;
                if (button != null)
                    button.BackColor = button == menuButton ? Theme.LampActive : Theme.Lamp;
            }
        }

        private void btnDashboard_Click(object sender, EventArgs e) { ShowPage(new DashboardPage(), "Dashboard", btnDashboard); }
        private void btnBooks_Click(object sender, EventArgs e) { ShowPage(new BooksPage(), "Books", btnBooks); }
        private void btnStudents_Click(object sender, EventArgs e) { ShowPage(new MemberPage(), "Members", btnStudents); }
        private void btnIssue_Click(object sender, EventArgs e) { ShowPage(new IssuePage(), "Issue & return", btnIssue); }
        private void btnFines_Click(object sender, EventArgs e) { ShowPage(new FinesPage(), "Fines", btnFines); }
        private void btnReports_Click(object sender, EventArgs e) { ShowPage(new ReportsPage(), "Reports", btnReports); }

        private void btnLibrarians_Click(object sender, EventArgs e)
        {
            if (!CurrentUser.IsAdmin)
            {
                MessageBox.Show("Administrator privileges are required to manage staff accounts.", "Access Denied",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ShowPage(new LibrariansPage(), "Librarians", btnLibrarians);
        }

        private void btnLogout_Click(object sender, EventArgs e)
        {
            SignedOut = true;
            Close();
        }
    }
}
