using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Windows.Forms;
using LibraryClient.Net;
using LibraryNet;

namespace LibraryClient
{
    /// <summary>Client window: connect, ask about book availability, receive notifications.</summary>
    public sealed class ClientForm : Form
    {
        private static readonly Color Lamp = Color.FromArgb(30, 59, 51);
        private static readonly Color Paper = Color.FromArgb(242, 244, 241);
        private static readonly Color Brass = Color.FromArgb(201, 151, 63);
        private static readonly Color Red = Color.FromArgb(181, 56, 75);
        private static readonly Color Green = Color.FromArgb(46, 125, 91);
        private static readonly Color Muted = Color.FromArgb(102, 117, 111);

        private readonly LibraryTcpClient client = new LibraryTcpClient();
        private readonly Stopwatch pingWatch = new Stopwatch();
        private bool connecting;
        private bool closing;

        private TextBox txtHost, txtPort, txtName, txtSearch, txtMessage;
        private Button btnConnect, btnDisconnect, btnSearch, btnCheck, btnPing, btnSend;
        private Label lblStatus, lblResult;
        private DataGridView grid;
        private ListBox lstNotifications, lstActivity;

        public ClientForm()
        {
            BuildUi();

            // events come from the background receive loop, so they go through UiThread.Post
            client.MessageReceived += fields => UiThread.Post(this, () => OnServerMessage(fields));
            client.Disconnected += reason => UiThread.Post(this, () => OnDisconnected(reason));
            client.Log += text => UiThread.Post(this, () => AddActivity(text));

            UpdateState();
        }

        // ------------------------------------------------------------------ UI construction

        private void BuildUi()
        {
            Text = "Library Client";
            Size = new Size(1020, 720);
            MinimumSize = new Size(900, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Paper;
            Font = new Font("Segoe UI", 9.5f);

            Panel header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Lamp };
            header.Controls.Add(new Label { Text = "Library Client", ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 15f), AutoSize = true, Location = new Point(18, 8) });
            header.Controls.Add(new Label { Text = "Check book availability and receive library notifications", ForeColor = Color.FromArgb(194, 209, 202), AutoSize = true, Location = new Point(20, 38) });

            // --- connection row
            Panel connection = new Panel { Dock = DockStyle.Top, Height = 84 };
            connection.Controls.Add(new Label { Text = "Server address", AutoSize = true, Location = new Point(18, 12) });
            txtHost = new TextBox { Text = Protocol.DefaultHost, Width = 150, Location = new Point(18, 32) };
            connection.Controls.Add(txtHost);
            connection.Controls.Add(new Label { Text = "Port", AutoSize = true, Location = new Point(184, 12) });
            txtPort = new TextBox { Text = Protocol.DefaultPort.ToString(), Width = 70, Location = new Point(184, 32) };
            connection.Controls.Add(txtPort);
            connection.Controls.Add(new Label { Text = "Your name", AutoSize = true, Location = new Point(270, 12) });
            txtName = new TextBox { Text = Environment.UserName, Width = 150, Location = new Point(270, 32) };
            connection.Controls.Add(txtName);

            btnConnect = MakeButton("Connect", new Point(440, 28), Green);
            btnDisconnect = MakeButton("Disconnect", new Point(568, 28), Red);
            btnConnect.Click += btnConnect_Click;
            btnDisconnect.Click += btnDisconnect_Click;
            connection.Controls.Add(btnConnect);
            connection.Controls.Add(btnDisconnect);

            lblStatus = new Label { AutoSize = true, Location = new Point(18, 62), Font = new Font("Segoe UI Semibold", 10f) };
            connection.Controls.Add(lblStatus);

            // --- search row
            Panel search = new Panel { Dock = DockStyle.Top, Height = 76 };
            search.Controls.Add(new Label { Text = "Search by title, author or ISBN", AutoSize = true, Location = new Point(18, 6) });
            txtSearch = new TextBox { Width = 330, Location = new Point(18, 28) };
            txtSearch.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; btnSearch_Click(s, e); }
            };
            search.Controls.Add(txtSearch);
            btnSearch = MakeButton("Search books", new Point(360, 24), Lamp);
            btnCheck = MakeButton("Check ISBN", new Point(488, 24), Brass);
            btnPing = MakeButton("Ping server", new Point(616, 24), Muted);
            btnSearch.Click += btnSearch_Click;
            btnCheck.Click += btnCheck_Click;
            btnPing.Click += btnPing_Click;
            search.Controls.AddRange(new Control[] { btnSearch, btnCheck, btnPing });
            lblResult = new Label { AutoSize = true, Location = new Point(18, 56), ForeColor = Muted };
            search.Controls.Add(lblResult);

            // --- message row (bottom)
            Panel messagePanel = new Panel { Dock = DockStyle.Bottom, Height = 62 };
            messagePanel.Controls.Add(new Label { Text = "Message to the library desk", AutoSize = true, Location = new Point(18, 4) });
            txtMessage = new TextBox { Location = new Point(18, 26), Width = 620, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            txtMessage.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; btnSend_Click(s, e); }
            };
            btnSend = MakeButton("Send message", new Point(650, 22), Lamp);
            btnSend.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSend.Click += btnSend_Click;
            messagePanel.Controls.Add(txtMessage);
            messagePanel.Controls.Add(btnSend);

            // --- results grid + two lists
            SplitContainer split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 200, BackColor = Paper };

            grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                ReadOnly = true,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
            };
            grid.Columns.Add("Id", "ID");
            grid.Columns.Add("Isbn", "ISBN");
            grid.Columns.Add("Title", "Title");
            grid.Columns.Add("Author", "Author");
            grid.Columns.Add("Copies", "Copies");
            grid.Columns.Add("Available", "On the shelf");
            grid.Columns.Add("Status", "Status");
            grid.Columns["Id"].FillWeight = 30;
            grid.Columns["Isbn"].FillWeight = 70;
            grid.Columns["Title"].FillWeight = 160;
            grid.Columns["Author"].FillWeight = 110;
            grid.Columns["Copies"].FillWeight = 40;
            grid.Columns["Available"].FillWeight = 55;
            grid.Columns["Status"].FillWeight = 70;
            grid.CellFormatting += grid_CellFormatting;
            split.Panel1.Controls.Add(grid);

            SplitContainer lower = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 480, BackColor = Paper };
            lower.Panel1.Controls.Add(MakeListPanel("Notifications from the library", out lstNotifications));
            lower.Panel2.Controls.Add(MakeListPanel("Connection activity", out lstActivity));
            split.Panel2.Controls.Add(lower);

            Controls.Add(split);
            Controls.Add(messagePanel);
            Controls.Add(search);
            Controls.Add(connection);
            Controls.Add(header);

            FormClosing += ClientForm_FormClosing;
        }

        private static Panel MakeListPanel(string title, out ListBox list)
        {
            Panel panel = new Panel { Dock = DockStyle.Fill };
            list = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9.5f) };
            panel.Controls.Add(list);
            panel.Controls.Add(new Label { Text = title, Dock = DockStyle.Top, Height = 24, Font = new Font("Segoe UI Semibold", 10f), Padding = new Padding(8, 3, 0, 0) });
            return panel;
        }

        private static Button MakeButton(string text, Point location, Color color)
        {
            Button button = new Button
            {
                Text = text,
                Location = location,
                Size = new Size(120, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = color,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderSize = 0;
            return button;
        }

        // ------------------------------------------------------------------ actions

        private async void btnConnect_Click(object sender, EventArgs e)
        {
            if (client.IsConnected || connecting)
            {
                MessageBox.Show("You are already connected to a server.", "Connect", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string host = txtHost.Text.Trim();
            if (host.Length == 0)
            {
                MessageBox.Show("Enter the server address (for example 127.0.0.1).", "Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtHost.Focus();
                return;
            }

            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Enter a port number between 1 and 65535 (the server default is " + Protocol.DefaultPort + ").",
                    "Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtPort.Focus();
                return;
            }

            string name = txtName.Text.Trim();
            if (name.Length == 0)
            {
                MessageBox.Show("Enter your name so the library knows who is connected.", "Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtName.Focus();
                return;
            }
            if (name.Length > Protocol.MaxNameLength)
            {
                MessageBox.Show("Your name can have at most " + Protocol.MaxNameLength + " characters.", "Connect", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtName.Focus();
                return;
            }

            connecting = true;
            SetStatus("Connecting to " + host + ":" + port + "...", Brass);
            UpdateState();
            try
            {
                await client.ConnectAsync(host, port, name, 5000);
            }
            catch (Exception ex) when (ex is SocketException || ex is TimeoutException || ex is IOException || ex is InvalidOperationException || ex is ObjectDisposedException)
            {
                string message = NetErrors.Describe(ex);
                AddActivity("Connection Failed: " + message);
                SetStatus("Not connected - " + message, Red);
                MessageBox.Show(message, "Connection failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                AddActivity("Network Error: " + ex.Message);
                SetStatus("Not connected - " + ex.Message, Red);
                MessageBox.Show(ex.Message, "Connection failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                connecting = false;
                UpdateState();
            }
        }

        private async void btnDisconnect_Click(object sender, EventArgs e)
        {
            if (!client.IsConnected)
            {
                MessageBox.Show("You are not connected.", "Disconnect", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            btnDisconnect.Enabled = false;
            try
            {
                await client.DisconnectAsync();
            }
            catch (Exception ex)
            {
                AddActivity("Network Error while disconnecting: " + ex.Message);
            }
            finally
            {
                UpdateState();
            }
        }

        private async void btnSearch_Click(object sender, EventArgs e)
        {
            string term = txtSearch.Text.Trim();
            if (!RequireConnection("Search")) return;
            if (term.Length == 0)
            {
                MessageBox.Show("Type a title, author or ISBN to search for.", "Search", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtSearch.Focus();
                return;
            }
            if (term.Length > 100)
            {
                MessageBox.Show("The search text is too long (maximum 100 characters).", "Search", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            lblResult.Text = "Searching...";
            await SendRequestAsync(Protocol.Pack(Protocol.Search, term), "SEARCH " + term);
        }

        private async void btnCheck_Click(object sender, EventArgs e)
        {
            if (!RequireConnection("Check ISBN")) return;
            string isbn = txtSearch.Text.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(isbn, @"^([0-9]{9}[0-9X]|[0-9]{13})$"))
            {
                MessageBox.Show("Type a valid ISBN (10 or 13 characters) in the search box.", "Check ISBN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtSearch.Focus();
                return;
            }
            lblResult.Text = "Checking...";
            await SendRequestAsync(Protocol.Pack(Protocol.Check, isbn), "CHECK " + isbn);
        }

        private async void btnPing_Click(object sender, EventArgs e)
        {
            if (!RequireConnection("Ping")) return;
            pingWatch.Restart();
            await SendRequestAsync(Protocol.Pack(Protocol.Ping), "PING");
        }

        private async void btnSend_Click(object sender, EventArgs e)
        {
            if (!RequireConnection("Send message")) return;
            string text = txtMessage.Text.Trim();
            if (text.Length == 0)
            {
                MessageBox.Show("Type a message first.", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtMessage.Focus();
                return;
            }
            if (text.Length > Protocol.MaxTextLength)
            {
                MessageBox.Show("The message is too long (maximum " + Protocol.MaxTextLength + " characters).", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (await SendRequestAsync(Protocol.Pack(Protocol.Message, text), "MSG " + text))
                txtMessage.Clear();
        }

        private bool RequireConnection(string title)
        {
            if (client.IsConnected) return true;
            MessageBox.Show("You are not connected to a server. Press Connect first.", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private async System.Threading.Tasks.Task<bool> SendRequestAsync(string message, string description)
        {
            try
            {
                await client.SendAsync(message);
                AddActivity("Message Sent: " + description);
                return true;
            }
            catch (Exception ex) when (ex is SocketException || ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                string text = NetErrors.Describe(ex);
                AddActivity("Network Error: " + text);
                lblResult.Text = "";
                MessageBox.Show(text, "Could not send", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                UpdateState();
            }
        }

        private async void ClientForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (closing || !client.IsConnected) return;

            e.Cancel = true;
            closing = true;
            Enabled = false;
            try
            {
                await client.DisconnectAsync();
            }
            catch (Exception ex)
            {
                Trace.WriteLine("Error while closing the connection: " + ex.Message);
            }
            finally
            {
                Close();
            }
        }

        // ------------------------------------------------------------------ messages from the server (UI thread)

        private void OnServerMessage(string[] f)
        {
            switch (f[0])
            {
                case Protocol.Welcome:
                    SetStatus("Connected to " + (f.Length > 2 ? f[2] : "server") + " as client #" + (f.Length > 1 ? f[1] : "?")
                        + " (" + (f.Length > 3 ? f[3] : "?") + " client(s) online)", Green);
                    AddActivity("Message Received: welcome from the server");
                    break;

                case Protocol.Results:
                    ShowResults(f);
                    break;

                case Protocol.Echo:
                    AddActivity("Message Received: " + (f.Length > 1 ? f[1] : ""));
                    break;

                case Protocol.Pong:
                    AddActivity("Message Received: PONG (" + pingWatch.ElapsedMilliseconds + " ms round trip)");
                    break;

                case Protocol.Broadcast:
                    AddNotification("[" + (f.Length > 1 ? f[1] : "Library") + "] " + (f.Length > 2 ? f[2] : ""));
                    AddActivity("Message Received: broadcast");
                    break;

                case Protocol.Availability:
                    if (f.Length >= 5)
                    {
                        int available;
                        int.TryParse(f[3], out available);
                        AddNotification(f[2] + ": " + f[3] + " of " + f[4] + " copies on the shelf" + (available > 0 ? " - available now" : " - all copies are out"));
                        UpdateGridRow(f[1], f[3], f[4]);
                    }
                    break;

                case Protocol.Error:
                    lblResult.Text = "";
                    AddActivity("Server Error: " + (f.Length > 1 ? f[1] : "unknown"));
                    SetStatus(f.Length > 1 ? f[1] : "The server reported an error.", Red);
                    break;

                case Protocol.Shutdown:
                    AddNotification("The server is shutting down.");
                    break;

                case Protocol.Goodbye:
                    AddActivity("Message Received: goodbye");
                    break;

                default:
                    AddActivity("Message Received: unknown message " + f[0]);
                    break;
            }
        }

        private void ShowResults(string[] f)
        {
            grid.Rows.Clear();
            int count;
            if (f.Length < 2 || !int.TryParse(f[1], out count) || f.Length < 2 + count * Protocol.FieldsPerBook)
            {
                lblResult.Text = "The server sent an unreadable answer.";
                AddActivity("Network Error: unreadable RESULTS message");
                return;
            }

            for (int i = 0; i < count; i++)
            {
                int o = 2 + i * Protocol.FieldsPerBook;
                int available;
                int.TryParse(f[o + 5], out available);
                grid.Rows.Add(f[o], f[o + 1].Length == 0 ? "-" : f[o + 1], f[o + 2], f[o + 3], f[o + 4], f[o + 5],
                    available > 0 ? "Available" : "All copies out");
            }

            lblResult.Text = count == 0 ? "No books matched." : count + " book(s) found.";
            AddActivity("Message Received: " + count + " book(s)");
            SetStatusConnected();
        }

        private void UpdateGridRow(string id, string available, string copies)
        {
            foreach (DataGridViewRow row in grid.Rows)
            {
                if ((string)row.Cells["Id"].Value != id) continue;
                int number;
                int.TryParse(available, out number);
                row.Cells["Copies"].Value = copies;
                row.Cells["Available"].Value = available;
                row.Cells["Status"].Value = number > 0 ? "Available" : "All copies out";
            }
        }

        private void OnDisconnected(string reason)
        {
            AddActivity("Client Disconnected: " + reason);
            SetStatus("Not connected - " + reason, reason.StartsWith("You disconnected") ? Muted : Red);
            if (!reason.StartsWith("You disconnected") && !closing)
                AddNotification(reason);
            UpdateState();
        }

        private void grid_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || grid.Columns[e.ColumnIndex].Name != "Status" || e.Value == null) return;
            e.CellStyle.ForeColor = e.Value.ToString() == "Available" ? Green : Red;
            e.CellStyle.Font = new Font("Segoe UI Semibold", 9.5f);
        }

        // ------------------------------------------------------------------ display helpers

        private void UpdateState()
        {
            bool connected = client.IsConnected;
            bool idle = !connected && !connecting;

            txtHost.Enabled = idle;
            txtPort.Enabled = idle;
            txtName.Enabled = idle;
            btnConnect.Enabled = idle;
            btnDisconnect.Enabled = connected;

            btnSearch.Enabled = connected;
            btnCheck.Enabled = connected;
            btnPing.Enabled = connected;
            btnSend.Enabled = connected;

            if (idle && lblStatus.Text.Length == 0)
                SetStatus("Not connected", Muted);
        }

        private void SetStatusConnected()
        {
            if (client.IsConnected && lblStatus.ForeColor == Red)
                SetStatus("Connected", Green);
        }

        private void SetStatus(string text, Color color)
        {
            lblStatus.Text = "●  " + text;
            lblStatus.ForeColor = color;
        }

        private void AddActivity(string text)
        {
            Append(lstActivity, DateTime.Now.ToString("HH:mm:ss") + "  " + text);
        }

        private void AddNotification(string text)
        {
            Append(lstNotifications, DateTime.Now.ToString("HH:mm:ss") + "  " + text);
        }

        private static void Append(ListBox list, string text)
        {
            list.Items.Add(text);
            while (list.Items.Count > 500) list.Items.RemoveAt(0);
            list.TopIndex = Math.Max(0, list.Items.Count - 1);
        }
    }
}
