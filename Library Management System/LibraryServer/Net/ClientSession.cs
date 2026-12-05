using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LibraryNet;

namespace LibraryServer.Net
{
    /// <summary>One connected client: its socket, stream and a write lock.</summary>
    public sealed class ClientSession
    {
        private readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
        private int closed;
        private int messagesIn;
        private int messagesOut;

        public int Id { get; private set; }
        public string Name { get; set; }
        public string RemoteEndPoint { get; private set; }
        public DateTime ConnectedAt { get; private set; }
        public TcpClient Client { get; private set; }
        public NetworkStream Stream { get; private set; }
        public Task RunTask { get; set; }

        public int MessagesIn { get { return Volatile.Read(ref messagesIn); } }
        public int MessagesOut { get { return Volatile.Read(ref messagesOut); } }
        public string Label { get { return "#" + Id + " " + Name; } }

        public ClientSession(int id, TcpClient client)
        {
            Id = id;
            Name = "Client" + id;
            Client = client;
            Stream = client.GetStream();
            ConnectedAt = DateTime.Now;
            EndPoint remote = client.Client.RemoteEndPoint;
            RemoteEndPoint = remote == null ? "unknown" : remote.ToString();
        }

        public void CountIncoming() { Interlocked.Increment(ref messagesIn); }

        /// <summary>
        /// Sends one message. The write lock makes sure two Tasks (for example a reply and a
        /// broadcast) never write to the same stream at the same time, which would mix up the bytes.
        /// </summary>
        public async Task SendAsync(string message, CancellationToken token)
        {
            await writeLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Protocol.WriteFrameAsync(Stream, message, token).ConfigureAwait(false);
                Interlocked.Increment(ref messagesOut);
            }
            finally
            {
                writeLock.Release();
            }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) == 1) return;
            try
            {
                Client.Close();
            }
            catch (Exception ex)
            {
                Trace.WriteLine("Closing client " + Id + " failed: " + ex.Message);
            }
        }
    }
}
