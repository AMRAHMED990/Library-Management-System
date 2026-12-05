using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibraryNet;

namespace Library_Manegement_System
{
    /// <summary>
    /// Entry point to the network module from inside the Library Management System:
    /// starts the Library Server and Library Client applications and checks whether a server is online.
    /// </summary>
    public partial class NetworkPage : UserControl
    {
        private bool pageClosed;

        public NetworkPage()
        {
            InitializeComponent();
            Disposed += (s, e) => pageClosed = true;
        }

        private async void NetworkPage_Load(object sender, EventArgs e)
        {
            await CheckServerAsync();
        }

        private void btnStartServer_Click(object sender, EventArgs e)
        {
            Launch("LibraryServer", "LibraryServer.exe");
        }

        private void btnOpenClient_Click(object sender, EventArgs e)
        {
            Launch("LibraryClient", "LibraryClient.exe");
        }

        private async void btnCheck_Click(object sender, EventArgs e)
        {
            await CheckServerAsync();
        }

        // ------------------------------------------------------------------ launching the other applications

        private static string FindExecutable(string projectFolder, string exeName)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, exeName),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", projectFolder, "bin", "Debug", exeName)),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", projectFolder, "bin", "Release", exeName))
            };
            foreach (string candidate in candidates)
                if (File.Exists(candidate)) return candidate;
            return null;
        }

        private void Launch(string projectFolder, string exeName)
        {
            string path = FindExecutable(projectFolder, exeName);
            if (path == null)
            {
                MessageBox.Show(exeName + " was not found. In Visual Studio choose Build > Build Solution first, "
                    + "so that all three projects are compiled.", "Network module", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = true });
            }
            catch (Win32Exception ex)
            {
                AppLog.Error("Could not start " + exeName, ex);
                MessageBox.Show("Could not start " + exeName + ": " + ex.Message, "Network module", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ------------------------------------------------------------------ server probe (async TCP)

        private async Task CheckServerAsync()
        {
            string host = txtHost.Text.Trim();
            int port;
            if (host.Length == 0)
            {
                MessageBox.Show("Enter the server address.", "Check server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Enter a port number between 1 and 65535.", "Check server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            btnCheck.Enabled = false;
            SetStatus("Checking " + host + ":" + port + "...", Theme.Brass);
            try
            {
                string answer = await ProbeAsync(host, port, 3000);
                if (!pageClosed) SetStatus("Online - " + answer, Theme.Green);
            }
            catch (Exception ex) when (ex is SocketException || ex is IOException || ex is TimeoutException || ex is ObjectDisposedException)
            {
                if (!pageClosed) SetStatus("Offline - " + NetErrors.Describe(ex), Theme.Red);
            }
            catch (Exception ex)
            {
                AppLog.Error("Server check failed", ex);
                if (!pageClosed) SetStatus("Offline - " + ex.Message, Theme.Red);
            }
            finally
            {
                if (!pageClosed) btnCheck.Enabled = true;
            }
        }

        /// <summary>Connects, introduces itself, waits for the WELCOME message, then says goodbye.</summary>
        private static async Task<string> ProbeAsync(string host, int port, int timeoutMs)
        {
            using (TcpClient client = new TcpClient())
            {
                Task connect = client.ConnectAsync(host, port);
                if (await Task.WhenAny(connect, Task.Delay(timeoutMs)) != connect)
                {
                    client.Close();
                    throw new TimeoutException("No answer within " + (timeoutMs / 1000) + " seconds.");
                }
                await connect;   // rethrows connection errors

                NetworkStream stream = client.GetStream();
                var none = System.Threading.CancellationToken.None;
                await Protocol.WriteFrameAsync(stream, Protocol.Pack(Protocol.Hello, "LMS status check"), none);

                Task<string> read = Protocol.ReadFrameAsync(stream, none);
                if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read)
                {
                    client.Close();
                    throw new TimeoutException("The server did not reply.");
                }

                string reply = await read;
                if (reply == null) throw new IOException("The server closed the connection.");
                string[] f = Protocol.Unpack(reply);
                if (f[0] != Protocol.Welcome) throw new IOException("That is not a Library Server.");

                await Protocol.WriteFrameAsync(stream, Protocol.Pack(Protocol.Bye), none);
                return "Library Server replied (" + (f.Length > 3 ? f[3] : "?") + " client(s) connected including this check)";
            }
        }

        private void SetStatus(string text, Color color)
        {
            lblStatus.Text = "Status: " + text;
            lblStatus.ForeColor = color;
        }
    }
}
