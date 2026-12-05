using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LibraryNet;

namespace LibraryClient.Net
{
    /// <summary>
    /// TCP client for the library server. After connecting it keeps ONE connection open and runs an
    /// asynchronous receive loop, so the server can push notifications at any time.
    /// Events are raised on a background thread; the UI marshals them itself.
    /// </summary>
    public sealed class LibraryTcpClient
    {
        private const int Idle = 0, Connecting = 1, Connected = 2;

        private readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
        private TcpClient tcp;
        private NetworkStream stream;
        private CancellationTokenSource cts;
        private Task receiveTask;
        private int state = Idle;

        public event Action<string[]> MessageReceived;   // one parsed message from the server
        public event Action<string> Disconnected;        // reason text
        public event Action<string> Log;

        public bool IsConnected { get { return Volatile.Read(ref state) == Connected; } }
        public bool IsBusy { get { return Volatile.Read(ref state) != Idle; } }

        /// <summary>
        /// Connects and introduces this client to the server. Throws SocketException, TimeoutException
        /// or IOException when the connection cannot be made (the caller shows the message).
        /// </summary>
        public async Task ConnectAsync(string host, int port, string clientName, int timeoutMs)
        {
            if (Interlocked.CompareExchange(ref state, Connecting, Idle) != Idle)
                throw new InvalidOperationException("The client is already connected (or connecting).");

            TcpClient newClient = new TcpClient();
            try
            {
                Raise(Log, "Connecting to " + host + ":" + port + "...");
                Task connect = newClient.ConnectAsync(host, port);
                Task winner = await Task.WhenAny(connect, Task.Delay(timeoutMs)).ConfigureAwait(false);
                if (winner != connect)
                {
                    newClient.Close();   // abandons the pending connect
                    Task observer = connect.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException("The server did not answer within " + (timeoutMs / 1000) + " seconds. Check the address and port.");
                }
                await connect.ConfigureAwait(false);   // rethrows a connection error, if any
                newClient.NoDelay = true;
            }
            catch
            {
                newClient.Close();
                Volatile.Write(ref state, Idle);
                throw;
            }

            CancellationTokenSource newCts = new CancellationTokenSource();
            NetworkStream newStream = newClient.GetStream();
            tcp = newClient;
            stream = newStream;
            cts = newCts;
            Volatile.Write(ref state, Connected);
            Raise(Log, "Connection established with " + host + ":" + port);

            receiveTask = Task.Run(() => ReceiveLoopAsync(newStream, newCts));

            try
            {
                await SendAsync(Protocol.Pack(Protocol.Hello, clientName)).ConfigureAwait(false);
            }
            catch
            {
                Teardown(null);
                throw;
            }
        }

        /// <summary>Says goodbye, stops the receive loop and closes the connection.</summary>
        public async Task DisconnectAsync()
        {
            if (!IsConnected) return;

            try
            {
                Task bye = SendAsync(Protocol.Pack(Protocol.Bye));
                await Task.WhenAny(bye, Task.Delay(1000)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                Raise(Log, "Could not say goodbye: " + NetErrors.Describe(ex));
            }

            Teardown("You disconnected from the server.");

            Task loop = receiveTask;
            if (loop != null)
                await Task.WhenAny(loop, Task.Delay(2000)).ConfigureAwait(false);
        }

        /// <summary>Sends one message. Writes are serialised so messages never get mixed together.</summary>
        public async Task SendAsync(string message)
        {
            NetworkStream localStream = stream;
            CancellationTokenSource localCts = cts;
            if (!IsConnected || localStream == null || localCts == null)
                throw new InvalidOperationException("You are not connected to a server.");

            CancellationToken token;
            try
            {
                token = localCts.Token;
            }
            catch (ObjectDisposedException)
            {
                throw new InvalidOperationException("You are not connected to a server.");
            }

            await writeLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Protocol.WriteFrameAsync(localStream, message, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
            {
                // the connection broke while sending: close it properly so the UI is restored
                Teardown("Connection lost while sending: " + NetErrors.Describe(ex));
                throw;
            }
            finally
            {
                writeLock.Release();
            }
        }

        private async Task ReceiveLoopAsync(NetworkStream localStream, CancellationTokenSource localCts)
        {
            CancellationToken token = localCts.Token;
            string reason = "The server closed the connection.";
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string message = await Protocol.ReadFrameAsync(localStream, token).ConfigureAwait(false);
                    if (message == null) break;   // the server closed the connection

                    string[] fields = Protocol.Unpack(message);
                    if (fields[0] == Protocol.Shutdown)
                        reason = fields.Length > 1 ? fields[1] : "The server is shutting down.";

                    Action<string[]> handler = MessageReceived;
                    if (handler != null) handler(fields);
                }
            }
            catch (OperationCanceledException)
            {
                reason = null;   // we closed it ourselves
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
            {
                reason = token.IsCancellationRequested ? null : "Connection lost: " + NetErrors.Describe(ex);
            }
            catch (Exception ex)
            {
                reason = "Unexpected error: " + ex.Message;
            }
            finally
            {
                Teardown(reason);
            }
        }

        /// <summary>Closes everything exactly once, and tells the UI why (reason null = no message).</summary>
        private void Teardown(string reason)
        {
            if (Interlocked.CompareExchange(ref state, Idle, Connected) != Connected) return;

            try
            {
                cts.Cancel();   // stops the receive loop and any pending send
                cts.Dispose();
            }
            catch (ObjectDisposedException ex)
            {
                Trace.WriteLine("Receive loop already finished: " + ex.Message);
            }

            try
            {
                if (stream != null) stream.Close();
                if (tcp != null) tcp.Close();
            }
            catch (Exception ex)
            {
                Trace.WriteLine("Closing the connection failed: " + ex.Message);
            }

            if (reason != null) Raise(Disconnected, reason);
            else Raise(Disconnected, "Disconnected.");
        }

        private static void Raise(Action<string> handler, string text)
        {
            if (handler != null) handler(text);
        }
    }
}
