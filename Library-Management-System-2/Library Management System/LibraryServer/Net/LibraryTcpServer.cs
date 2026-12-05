using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LibraryNet;
using LibraryServer.Data;

namespace LibraryServer.Net
{
    public sealed class ClientInfo
    {
        public int Id;
        public string Name;
        public string EndPoint;
        public DateTime ConnectedAt;
        public int MessagesIn;
        public int MessagesOut;
    }

    public sealed class ServerStats
    {
        public int ConnectedClients;
        public long TotalConnections;
        public long MessagesReceived;
        public long MessagesSent;
    }

    /// <summary>
    /// TCP server for the library: accepts many clients at the same time (one Task each),
    /// answers book availability requests from the database, echoes messages, and broadcasts
    /// notifications. All events are raised on background threads; the UI marshals them itself.
    /// </summary>
    public sealed class LibraryTcpServer
    {
        private const int MaxClients = 50;
        private const int SendTimeoutMs = 10000;

        // The list of connected clients is shared by the accept loop, every client Task,
        // the broadcast code and the UI. Every access goes through this lock.
        private readonly object clientsLock = new object();
        private readonly List<ClientSession> clients = new List<ClientSession>();

        private readonly IBookSource repository;
        private TcpListener listener;
        private CancellationTokenSource cts;
        private Task acceptTask;
        private Task watcherTask;
        private int nextClientId;
        private long totalConnections;
        private long messagesReceived;
        private long messagesSent;
        private volatile bool running;

        public event Action<string> LogMessage;
        public event Action ClientsChanged;

        public LibraryTcpServer(IBookSource repository)
        {
            this.repository = repository;
            NotifyAvailability = true;
            WatchIntervalSeconds = 5;
        }

        public bool IsRunning { get { return running; } }
        public int Port { get; private set; }
        public volatile bool NotifyAvailability;
        public int WatchIntervalSeconds;

        // ---------------------------------------------------------------- start / stop

        /// <summary>Starts listening. Throws SocketException if the port is already in use.</summary>
        public void Start(int port)
        {
            if (running) throw new InvalidOperationException("The server is already running.");

            TcpListener newListener = new TcpListener(IPAddress.Any, port);
            newListener.Start();   // throws if the port is taken

            CancellationTokenSource newCts = new CancellationTokenSource();
            listener = newListener;
            cts = newCts;
            Port = port;
            running = true;

            Interlocked.Exchange(ref totalConnections, 0);
            Interlocked.Exchange(ref messagesReceived, 0);
            Interlocked.Exchange(ref messagesSent, 0);

            Log("Server Started");
            Log("Server Listening on port " + port);

            CancellationToken token = newCts.Token;
            acceptTask = Task.Run(() => AcceptLoopAsync(newListener, token));
            watcherTask = Task.Run(() => AvailabilityWatcherAsync(token));
        }

        /// <summary>Stops accepting, tells the clients, closes every connection and waits for the Tasks.</summary>
        public async Task StopAsync()
        {
            if (!running) return;
            running = false;
            Log("Server Stopping...");

            CancellationTokenSource localCts = cts;
            TcpListener localListener = listener;
            Task localAccept = acceptTask;
            Task localWatcher = watcherTask;

            localCts.Cancel();
            try
            {
                localListener.Stop();   // makes the pending AcceptTcpClientAsync fail so the loop can end
            }
            catch (SocketException ex)
            {
                Log("Network Error while stopping the listener: " + NetErrors.Describe(ex));
            }

            ClientSession[] sessions = SnapshotSessions();

            // best effort: let every client know the server is going away
            string shutdownMessage = Protocol.Pack(Protocol.Shutdown, "The server is shutting down.");
            foreach (ClientSession session in sessions)
            {
                try
                {
                    Task send = session.SendAsync(shutdownMessage, CancellationToken.None);
                    await Task.WhenAny(send, Task.Delay(1000)).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsConnectionProblem(ex))
                {
                    Log("Could not notify " + session.Label + " about the shutdown: " + NetErrors.Describe(ex));
                }
            }

            foreach (ClientSession session in sessions)
                session.Close();

            List<Task> pending = new List<Task>();
            pending.Add(localAccept);
            pending.Add(localWatcher);
            foreach (ClientSession session in sessions)
                if (session.RunTask != null) pending.Add(session.RunTask);

            try
            {
                await Task.WhenAny(Task.WhenAll(pending), Task.Delay(3000)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Network Error while waiting for connections to finish: " + ex.Message);
            }

            lock (clientsLock)
            {
                clients.Clear();
            }
            RaiseClientsChanged();

            localCts.Dispose();
            Log("Server Stopped");
        }

        // ---------------------------------------------------------------- accepting clients

        private async Task AcceptLoopAsync(TcpListener localListener, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    TcpClient tcp;
                    try
                    {
                        tcp = await localListener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;   // the listener was stopped
                    }
                    catch (SocketException ex)
                    {
                        if (token.IsCancellationRequested) break;
                        Log("Network Error while accepting a client: " + NetErrors.Describe(ex));
                        await Task.Delay(200, token).ConfigureAwait(false);
                        continue;
                    }

                    OnClientAccepted(tcp, token);
                }
            }
            catch (OperationCanceledException)
            {
                // normal: the server is stopping
            }
            catch (Exception ex)
            {
                Log("Network Error: the accept loop stopped unexpectedly: " + ex.Message);
            }
        }

        private void OnClientAccepted(TcpClient tcp, CancellationToken token)
        {
            ClientSession session;
            try
            {
                tcp.NoDelay = true;
                session = new ClientSession(Interlocked.Increment(ref nextClientId), tcp);
            }
            catch (Exception ex) when (IsConnectionProblem(ex))
            {
                Log("Connection Failed: could not set up a new client (" + NetErrors.Describe(ex) + ")");
                tcp.Close();
                return;
            }

            bool tooMany;
            lock (clientsLock)
            {
                tooMany = clients.Count >= MaxClients;
                if (!tooMany) clients.Add(session);
            }

            if (tooMany)
            {
                Log("Connection refused from " + session.RemoteEndPoint + ": too many clients");
                RejectAsync(session);
                return;
            }

            Interlocked.Increment(ref totalConnections);
            Log("Client Connected: #" + session.Id + " from " + session.RemoteEndPoint);
            RaiseClientsChanged();

            session.RunTask = Task.Run(() => HandleClientAsync(session, token));
        }

        private async void RejectAsync(ClientSession session)
        {
            try
            {
                await session.SendAsync(Protocol.Pack(Protocol.Error, "The server is full. Try again later."), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsConnectionProblem(ex))
            {
                Log("Could not tell a rejected client why: " + NetErrors.Describe(ex));
            }
            finally
            {
                session.Close();
            }
        }

        // ---------------------------------------------------------------- one client

        private async Task HandleClientAsync(ClientSession session, CancellationToken token)
        {
            string reason = "client closed the connection";
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string message = await Protocol.ReadFrameAsync(session.Stream, token).ConfigureAwait(false);
                    if (message == null) break;   // clean disconnect

                    session.CountIncoming();
                    Interlocked.Increment(ref messagesReceived);
                    Log("Message Received from " + session.Label + ": " + Shorten(message));

                    bool keepOpen = await DispatchAsync(session, message, token).ConfigureAwait(false);
                    if (!keepOpen)
                    {
                        reason = "client said goodbye";
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                reason = "server is stopping";
            }
            catch (Exception ex) when (IsConnectionProblem(ex))
            {
                reason = token.IsCancellationRequested ? "server is stopping" : "connection lost (" + NetErrors.Describe(ex) + ")";
            }
            catch (Exception ex)
            {
                reason = "unexpected error: " + ex.Message;
                Log("Network Error with " + session.Label + ": " + ex);
            }
            finally
            {
                RemoveClient(session, reason);
            }
        }

        /// <summary>Handles one request. Returns false when the connection should be closed.</summary>
        private async Task<bool> DispatchAsync(ClientSession session, string message, CancellationToken token)
        {
            string[] fields = Protocol.Unpack(message);
            string command = fields[0].Trim().ToUpperInvariant();

            switch (command)
            {
                case Protocol.Hello:
                {
                    string name = CleanName(fields.Length > 1 ? fields[1] : "");
                    session.Name = name.Length > 0 ? name : "Client" + session.Id;
                    Log("Client #" + session.Id + " identified as " + session.Name);
                    RaiseClientsChanged();
                    await ReplyAsync(session, Protocol.Pack(Protocol.Welcome, session.Id.ToString(),
                        "Library Server", CountClients().ToString()), token).ConfigureAwait(false);
                    return true;
                }

                case Protocol.Search:
                {
                    string term = fields.Length > 1 ? fields[1].Trim() : "";
                    if (term.Length == 0 || term.Length > 100)
                    {
                        await ReplyAsync(session, Protocol.Pack(Protocol.Error, "Type 1 to 100 characters to search for."), token).ConfigureAwait(false);
                        return true;
                    }
                    await AnswerQueryAsync(session, () => repository.SearchAsync(term, 25, token), token).ConfigureAwait(false);
                    return true;
                }

                case Protocol.Check:
                {
                    string isbn = fields.Length > 1 ? fields[1].Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant() : "";
                    if (!System.Text.RegularExpressions.Regex.IsMatch(isbn, @"^([0-9]{9}[0-9X]|[0-9]{13})$"))
                    {
                        await ReplyAsync(session, Protocol.Pack(Protocol.Error, "That is not a valid ISBN (10 or 13 characters)."), token).ConfigureAwait(false);
                        return true;
                    }
                    await AnswerQueryAsync(session, () => repository.FindByIsbnAsync(isbn, token), token).ConfigureAwait(false);
                    return true;
                }

                case Protocol.Message:
                {
                    string text = fields.Length > 1 ? fields[1].Trim() : "";
                    if (text.Length == 0)
                    {
                        await ReplyAsync(session, Protocol.Pack(Protocol.Error, "The message is empty."), token).ConfigureAwait(false);
                        return true;
                    }
                    if (text.Length > Protocol.MaxTextLength) text = text.Substring(0, Protocol.MaxTextLength);
                    Log("Chat from " + session.Label + ": " + text);
                    await ReplyAsync(session, Protocol.Pack(Protocol.Echo, "Server received: " + text), token).ConfigureAwait(false);
                    return true;
                }

                case Protocol.Ping:
                    await ReplyAsync(session, Protocol.Pack(Protocol.Pong), token).ConfigureAwait(false);
                    return true;

                case Protocol.Bye:
                    await ReplyAsync(session, Protocol.Pack(Protocol.Goodbye, "Goodbye!"), token).ConfigureAwait(false);
                    return false;

                default:
                    await ReplyAsync(session, Protocol.Pack(Protocol.Error, "Unknown request: " + Shorten(command)), token).ConfigureAwait(false);
                    return true;
            }
        }

        private async Task AnswerQueryAsync(ClientSession session, Func<Task<List<BookRow>>> query, CancellationToken token)
        {
            List<BookRow> books;
            try
            {
                books = await query().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
            {
                Log("Database Error while answering " + session.Label + ": " + ex.Message);
                await ReplyAsync(session, Protocol.Pack(Protocol.Error,
                    "The library database is not available right now. Please try again later."), token).ConfigureAwait(false);
                return;
            }

            List<string> fields = new List<string>();
            fields.Add(Protocol.Results);
            fields.Add(books.Count.ToString());
            foreach (BookRow book in books)
            {
                fields.Add(book.Id.ToString());
                fields.Add(book.Isbn);
                fields.Add(book.Title);
                fields.Add(book.Author);
                fields.Add(book.Copies.ToString());
                fields.Add(book.Available.ToString());
            }
            await ReplyAsync(session, Protocol.Pack(fields.ToArray()), token).ConfigureAwait(false);
        }

        private void RemoveClient(ClientSession session, string reason)
        {
            bool removed;
            lock (clientsLock)
            {
                removed = clients.Remove(session);
            }
            session.Close();

            if (removed)
            {
                Log("Client Disconnected: " + session.Label + " (" + reason + ")");
                RaiseClientsChanged();
            }
        }

        // ---------------------------------------------------------------- sending

        private async Task ReplyAsync(ClientSession session, string message, CancellationToken token)
        {
            await SendWithTimeoutAsync(session, message, token).ConfigureAwait(false);
            Interlocked.Increment(ref messagesSent);
            Log("Message Sent to " + session.Label + ": " + Shorten(message));
        }

        private static async Task SendWithTimeoutAsync(ClientSession session, string message, CancellationToken token)
        {
            Task send = session.SendAsync(message, token);
            Task winner = await Task.WhenAny(send, Task.Delay(SendTimeoutMs, token)).ConfigureAwait(false);
            if (winner != send)
            {
                Task observer = send.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                session.Close();
                throw new IOException("The client is not reading data (send timed out).");
            }
            await send.ConfigureAwait(false);
        }

        /// <summary>Sends one message to every connected client. Returns how many received it.</summary>
        public async Task<int> BroadcastAsync(string from, string text)
        {
            string message = Protocol.Pack(Protocol.Broadcast, from, text);
            ClientSession[] sessions = SnapshotSessions();
            if (sessions.Length == 0) return 0;

            Task<bool>[] sends = sessions.Select(s => TrySendAsync(s, message)).ToArray();
            bool[] results = await Task.WhenAll(sends).ConfigureAwait(false);
            int delivered = results.Count(r => r);
            Log("Broadcast sent to " + delivered + " of " + sessions.Length + " client(s): " + Shorten(text));
            return delivered;
        }

        /// <summary>Sends a message to one client chosen in the server window.</summary>
        public async Task<bool> SendToClientAsync(int clientId, string from, string text)
        {
            ClientSession target;
            lock (clientsLock)
            {
                target = clients.FirstOrDefault(c => c.Id == clientId);
            }
            if (target == null) return false;

            bool ok = await TrySendAsync(target, Protocol.Pack(Protocol.Broadcast, from, text)).ConfigureAwait(false);
            if (ok) Log("Message Sent to " + target.Label + ": " + Shorten(text));
            return ok;
        }

        private async Task<bool> TrySendAsync(ClientSession session, string message)
        {
            try
            {
                await SendWithTimeoutAsync(session, message, CancellationToken.None).ConfigureAwait(false);
                Interlocked.Increment(ref messagesSent);
                return true;
            }
            catch (Exception ex) when (IsConnectionProblem(ex))
            {
                Log("Network Error sending to " + session.Label + ": " + NetErrors.Describe(ex));
                RemoveClient(session, "send failed");
                return false;
            }
        }

        // ---------------------------------------------------------------- availability notifications

        /// <summary>
        /// Looks at the book table every few seconds. When a librarian issues or returns a book in the
        /// main application, the number of copies on the shelf changes, and every client gets a notification.
        /// </summary>
        private async Task AvailabilityWatcherAsync(CancellationToken token)
        {
            Dictionary<int, BookRow> last = null;
            bool databaseErrorShown = false;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (NotifyAvailability)
                    {
                        List<BookRow> books = await repository.SnapshotAsync(token).ConfigureAwait(false);
                        Dictionary<int, BookRow> now = books.ToDictionary(b => b.Id);

                        if (last != null)
                        {
                            foreach (BookRow book in now.Values)
                            {
                                BookRow before;
                                if (last.TryGetValue(book.Id, out before) && before.Available != book.Available)
                                {
                                    Log("Availability changed: " + book.Title + " now " + book.Available + "/" + book.Copies);
                                    string message = Protocol.Pack(Protocol.Availability, book.Id.ToString(),
                                        book.Title, book.Available.ToString(), book.Copies.ToString());
                                    await SendToAllAsync(message).ConfigureAwait(false);
                                }
                            }
                        }
                        last = now;
                        databaseErrorShown = false;
                    }
                    else
                    {
                        last = null;   // start from a fresh baseline when it is switched back on
                    }

                    await Task.Delay(Math.Max(1, WatchIntervalSeconds) * 1000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
                {
                    if (!databaseErrorShown)
                        Log("Database Error: availability notifications are paused (" + ex.Message + ")");
                    databaseErrorShown = true;
                    try
                    {
                        await Task.Delay(10000, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private async Task SendToAllAsync(string message)
        {
            ClientSession[] sessions = SnapshotSessions();
            if (sessions.Length == 0) return;
            await Task.WhenAll(sessions.Select(s => TrySendAsync(s, message))).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- information for the UI

        public List<ClientInfo> GetClients()
        {
            lock (clientsLock)
            {
                return clients.Select(c => new ClientInfo
                {
                    Id = c.Id,
                    Name = c.Name,
                    EndPoint = c.RemoteEndPoint,
                    ConnectedAt = c.ConnectedAt,
                    MessagesIn = c.MessagesIn,
                    MessagesOut = c.MessagesOut
                }).ToList();
            }
        }

        public ServerStats GetStats()
        {
            return new ServerStats
            {
                ConnectedClients = CountClients(),
                TotalConnections = Interlocked.Read(ref totalConnections),
                MessagesReceived = Interlocked.Read(ref messagesReceived),
                MessagesSent = Interlocked.Read(ref messagesSent)
            };
        }

        public static IEnumerable<string> LocalAddresses()
        {
            List<string> addresses = new List<string>();
            try
            {
                foreach (IPAddress address in Dns.GetHostAddresses(Dns.GetHostName()))
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        addresses.Add(address.ToString());
            }
            catch (SocketException ex)
            {
                System.Diagnostics.Trace.WriteLine("Could not read local addresses: " + ex.Message);
            }
            return addresses;
        }

        // ---------------------------------------------------------------- helpers

        private ClientSession[] SnapshotSessions()
        {
            lock (clientsLock)
            {
                return clients.ToArray();
            }
        }

        private int CountClients()
        {
            lock (clientsLock)
            {
                return clients.Count;
            }
        }

        private void Log(string text)
        {
            Action<string> handler = LogMessage;
            if (handler != null) handler(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
        }

        private void RaiseClientsChanged()
        {
            Action handler = ClientsChanged;
            if (handler != null) handler();
        }

        private static bool IsConnectionProblem(Exception ex)
        {
            return ex is IOException || ex is SocketException || ex is ObjectDisposedException
                || ex is TimeoutException || ex is InvalidOperationException;
        }

        private static string Shorten(string text)
        {
            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length <= 120 ? text : text.Substring(0, 117) + "...";
        }

        private static string CleanName(string name)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in (name ?? "").Trim())
                if (!char.IsControl(c)) sb.Append(c);
            string clean = sb.ToString();
            return clean.Length <= Protocol.MaxNameLength ? clean : clean.Substring(0, Protocol.MaxNameLength);
        }
    }
}
