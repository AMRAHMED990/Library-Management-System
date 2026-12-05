using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net.Sockets;
using System.Windows.Forms;
using LibraryNet;
using LibraryServer.Data;
using LibraryServer.Net;

namespace LibraryServer
{
    /// <summary>Server window: start/stop, connected clients, live log, broadcast.</summary>
    public sealed class ServerForm : Form
    {
        private static readonly Color Lamp = Color.FromArgb(30, 59, 51);
        private static readonly Color Paper = Color.FromArgb(242, 244, 241);
        private static readonly Color Brass = Color.FromArgb(201, 151, 63);
        private static readonly Color Red = Color.FromArgb(181, 56, 75);
        private static readonly Color Green = Color.FromArgb(46, 125, 91);

        private readonly LibraryTcpServer server;
        private readonly Timer refreshTimer = new Timer();
        private bool closing;

        private TextBox txtPort;
        private Button btnStart, btnStop, btnBroadcast, btnSendSelected, btnClearLog;
        private Label lblStatus, lblAddresses, lblStats;
        private ListView lvClients;
        private ListBox lstLog;
        private TextBox txtMessage;
        private CheckBox chkAvailability;

        public ServerForm(BookRepository repository)
        {
            server = new LibraryTcpServer(repository);
            BuildUi();

            // the server raises these on background threads, so they go through UiThread.Post
            server.LogMessage += text => UiThread.Post(this, () => AppendLog(text));
            server.ClientsChanged += () => UiThread.Post(this, RefreshClients);

            refreshTimer.Interval = 1000;
            refreshTimer.Tick += (s, e) => { RefreshClients(); RefreshStats(); };
            refreshTimer.Start();

            UpdateState();
        }

        // ------------------------------------------------------------------ UI construction

        private void BuildUi()
        {
            Text = "Library Server";
            Size = new Size(1020, 700);
            MinimumSize = new Size(900, 600);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Paper;
            Font = new Font("Segoe UI", 9.5f);

            Panel header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Lamp };
            Label title = new Label
            {
                Text = "Library Server",
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 15f),
                AutoSize = true,
                Location = new Point(18, 8)
            };
            Label subtitle = new Label
            {
                Text = "Book availability requests and notifications over TCP",
                ForeColor = Color.FromArgb(194, 209, 202),
                AutoSize = true,
                Location = new Point(20, 38)
            };
            header.Controls.Add(title);
            header.Controls.Add(subtitle);

            Panel controls = new Panel { Dock = DockStyle.Top, Height = 74, Padding = new Padding(16, 10, 16, 6) };
            Label lblPort = new Label { Text = "Port", AutoSize = true, Location = new Point(18, 16) };
            txtPort = new TextBox { Text = Protocol.DefaultPort.ToString(), Width = 70, Location = new Point(58, 12) };
            btnStart = MakeButton("Start Server", new Point(144, 9), Green);
            btnStop = MakeButton("Stop Server", new Point(272, 9), Red);
            btnStart.Click += btnStart_Click;
            btnStop.Click += btnStop_Click;

            lblStatus = new Label { AutoSize = true, Location = new Point(410, 15), Font = new Font("Segoe UI Semibold", 10.5f) };
            lblAddresses = new Label { AutoSize = true, Location = new Point(18, 48), ForeColor = Color.FromArgb(102, 117, 111) };
            controls.Controls.AddRange(new Control[] { lblPort, txtPort, btnStart, btnStop, lblStatus, lblAddresses });

            Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 112, Padding = new Padding(16, 8, 16, 8) };
            Label lblSend = new Label { Text = "Message to clients", AutoSize = true, Location = new Point(16, 10) };
            txtMessage = new TextBox { Location = new Point(16, 32), Width = 520, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            txtMessage.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; btnBroadcast_Click(s, e); }
            };
            btnBroadcast = MakeButton("Broadcast to all", new Point(548, 28), Lamp);
            btnBroadcast.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBroadcast.Width = 140;
            btnSendSelected = MakeButton("Send to selected", new Point(698, 28), Brass);
            btnSendSelected.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSendSelected.Width = 140;
            btnClearLog = MakeButton("Clear log", new Point(848, 28), Color.FromArgb(102, 117, 111));
            btnClearLog.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClearLog.Width = 110;
            btnBroadcast.Click += btnBroadcast_Click;
            btnSendSelected.Click += btnSendSelected_Click;
            btnClearLog.Click += (s, e) => lstLog.Items.Clear();

            chkAvailability = new CheckBox
            {
                Text = "Notify clients when a book's availability changes (checked every few seconds)",
                Checked = true,
                AutoSize = true,
                Location = new Point(16, 66)
            };
            chkAvailability.CheckedChanged += (s, e) => server.NotifyAvailability = chkAvailability.Checked;

            lblStats = new Label { AutoSize = true, Location = new Point(16, 90), ForeColor = Color.FromArgb(102, 117, 111) };
            bottom.Controls.AddRange(new Control[] { lblSend, txtMessage, btnBroadcast, btnSendSelected, btnClearLog, chkAvailability, lblStats });

            SplitContainer split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterDistance = 190,
                BackColor = Paper
            };

            Label lblClients = new Label { Text = "Connected clients", Dock = DockStyle.Top, Height = 26, Font = new Font("Segoe UI Semibold", 10f), Padding = new Padding(16, 4, 0, 0) };
            lvClients = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = false,
                GridLines = true
            };
            lvClients.Columns.Add("ID", 50);
            lvClients.Columns.Add("Name", 180);
            lvClients.Columns.Add("Address", 190);
            lvClients.Columns.Add("Connected at", 110);
            lvClients.Columns.Add("Received", 80);
            lvClients.Columns.Add("Sent", 80);
            split.Panel1.Controls.Add(lvClients);
            split.Panel1.Controls.Add(lblClients);

            Label lblLog = new Label { Text = "Server log", Dock = DockStyle.Top, Height = 26, Font = new Font("Segoe UI Semibold", 10f), Padding = new Padding(16, 4, 0, 0) };
            lstLog = new ListBox { Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f), HorizontalScrollbar = true, BorderStyle = BorderStyle.FixedSingle };
            split.Panel2.Controls.Add(lstLog);
            split.Panel2.Controls.Add(lblLog);

            Controls.Add(split);
            Controls.Add(bottom);
            Controls.Add(controls);
            Controls.Add(header);

            FormClosing += ServerForm_FormClosing;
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

        private void btnStart_Click(object sender, EventArgs e)
        {
            if (server.IsRunning)
            {
                MessageBox.Show("The server is already running.", "Start server", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Enter a port number between 1 and 65535 (for example " + Protocol.DefaultPort + ").",
                    "Start server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                txtPort.Focus();
                return;
            }

            try
            {
                server.Start(port);
            }
            catch (SocketException ex)
            {
                string message = NetErrors.Describe(ex);
                AppendLog(DateTime.Now.ToString("HH:mm:ss") + "  Network Error: " + message);
                MessageBox.Show(message, "Could not start the server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception ex)
            {
                AppendLog(DateTime.Now.ToString("HH:mm:ss") + "  Network Error: " + ex.Message);
                MessageBox.Show(ex.Message, "Could not start the server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UpdateState();
            }
        }

        private async void btnStop_Click(object sender, EventArgs e)
        {
            if (!server.IsRunning)
            {
                MessageBox.Show("The server is not running.", "Stop server", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            btnStop.Enabled = false;
            btnStart.Enabled = false;
            lblStatus.Text = "Stopping...";
            try
            {
                await server.StopAsync();
            }
            catch (Exception ex)
            {
                AppendLog(DateTime.Now.ToString("HH:mm:ss") + "  Network Error while stopping: " + ex.Message);
                MessageBox.Show(ex.Message, "Stop server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                UpdateState();
                RefreshClients();
            }
        }

        private async void btnBroadcast_Click(object sender, EventArgs e)
        {
            if (!server.IsRunning)
            {
                MessageBox.Show("Start the server first.", "Broadcast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string text = txtMessage.Text.Trim();
            if (text.Length == 0)
            {
                MessageBox.Show("Type a message to broadcast.", "Broadcast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (text.Length > Protocol.MaxTextLength)
            {
                MessageBox.Show("The message is too long (maximum " + Protocol.MaxTextLength + " characters).", "Broadcast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            btnBroadcast.Enabled = false;
            try
            {
                int delivered = await server.BroadcastAsync("Library", text);
                if (delivered == 0)
                    MessageBox.Show("No clients are connected, so nobody received the message.", "Broadcast", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else
                    txtMessage.Clear();
            }
            catch (Exception ex)
            {
                AppendLog(DateTime.Now.ToString("HH:mm:ss") + "  Network Error: " + ex.Message);
                MessageBox.Show(ex.Message, "Broadcast", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnBroadcast.Enabled = server.IsRunning;
            }
        }

        private async void btnSendSelected_Click(object sender, EventArgs e)
        {
            if (!server.IsRunning)
            {
                MessageBox.Show("Start the server first.", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (lvClients.SelectedItems.Count == 0)
            {
                MessageBox.Show("Select a client in the list first.", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string text = txtMessage.Text.Trim();
            if (text.Length == 0)
            {
                MessageBox.Show("Type a message to send.", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int clientId = (int)lvClients.SelectedItems[0].Tag;
            btnSendSelected.Enabled = false;
            try
            {
                bool sent = await server.SendToClientAsync(clientId, "Library", text);
                if (sent)
                    txtMessage.Clear();
                else
                    MessageBox.Show("That client is no longer connected.", "Send message", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                AppendLog(DateTime.Now.ToString("HH:mm:ss") + "  Network Error: " + ex.Message);
                MessageBox.Show(ex.Message, "Send message", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnSendSelected.Enabled = server.IsRunning;
            }
        }

        // Closing the window while the server runs stops it first, so no connection or Task is left behind.
        private async void ServerForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (closing || !server.IsRunning) return;

            e.Cancel = true;
            closing = true;
            Enabled = false;
            try
            {
                await server.StopAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine("Error while closing the server: " + ex.Message);
            }
            finally
            {
                refreshTimer.Stop();
                Close();
            }
        }

        // ------------------------------------------------------------------ display (UI thread only)

        private void UpdateState()
        {
            bool running = server.IsRunning;
            btnStart.Enabled = !running;
            btnStop.Enabled = running;
            txtPort.Enabled = !running;
            btnBroadcast.Enabled = running;
            btnSendSelected.Enabled = running;

            lblStatus.Text = running ? "●  Listening on port " + server.Port : "●  Stopped";
            lblStatus.ForeColor = running ? Green : Red;

            List<string> addresses = LibraryTcpServer.LocalAddresses().ToList();
            string port = running ? server.Port.ToString() : txtPort.Text.Trim();
            lblAddresses.Text = "Clients on this computer connect to 127.0.0.1:" + port
                + (addresses.Count > 0 ? "     Other computers: " + string.Join(", ", addresses.Select(a => a + ":" + port)) : "");
            RefreshStats();
        }

        private void AppendLog(string text)
        {
            lstLog.Items.Add(text);
            while (lstLog.Items.Count > 1000) lstLog.Items.RemoveAt(0);
            lstLog.TopIndex = Math.Max(0, lstLog.Items.Count - 1);
        }

        private void RefreshStats()
        {
            ServerStats stats = server.GetStats();
            lblStats.Text = "Clients connected: " + stats.ConnectedClients + "     Total connections: " + stats.TotalConnections
                + "     Messages received: " + stats.MessagesReceived + "     Messages sent: " + stats.MessagesSent;
        }

        private void RefreshClients()
        {
            List<ClientInfo> now = server.GetClients();
            int selectedId = lvClients.SelectedItems.Count > 0 ? (int)lvClients.SelectedItems[0].Tag : -1;

            lvClients.BeginUpdate();
            try
            {
                // remove clients that are gone
                for (int i = lvClients.Items.Count - 1; i >= 0; i--)
                {
                    int id = (int)lvClients.Items[i].Tag;
                    if (!now.Any(c => c.Id == id)) lvClients.Items.RemoveAt(i);
                }

                foreach (ClientInfo client in now)
                {
                    ListViewItem item = lvClients.Items.Cast<ListViewItem>().FirstOrDefault(x => (int)x.Tag == client.Id);
                    if (item == null)
                    {
                        item = new ListViewItem(client.Id.ToString()) { Tag = client.Id };
                        item.SubItems.Add(client.Name);
                        item.SubItems.Add(client.EndPoint);
                        item.SubItems.Add(client.ConnectedAt.ToString("HH:mm:ss"));
                        item.SubItems.Add(client.MessagesIn.ToString());
                        item.SubItems.Add(client.MessagesOut.ToString());
                        lvClients.Items.Add(item);
                    }
                    else
                    {
                        item.SubItems[1].Text = client.Name;
                        item.SubItems[4].Text = client.MessagesIn.ToString();
                        item.SubItems[5].Text = client.MessagesOut.ToString();
                    }
                    if (client.Id == selectedId) item.Selected = true;
                }
            }
            finally
            {
                lvClients.EndUpdate();
            }
        }
    }
}
