using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// This file is shared (linked) by the LibraryServer and LibraryClient projects,
// so both sides use exactly the same message format.
namespace LibraryNet
{
    /// <summary>
    /// The wire protocol between the library Server and Clients.
    ///
    /// Framing: every message is sent as a 4-byte big-endian length followed by that many
    /// UTF-8 bytes. TCP is a byte stream (it can merge or split writes), so the length
    /// prefix is what tells the receiver where one message ends and the next begins.
    ///
    /// Payload: fields separated by '|', for example  SEARCH|clean code
    /// '|', '\' and line breaks inside a field are escaped so they can never be confused
    /// with the separator.
    /// </summary>
    public static class Protocol
    {
        public const int DefaultPort = 9000;
        public const string DefaultHost = "127.0.0.1";
        public const int MaxFrameBytes = 64 * 1024;   // refuse anything bigger (protects the server)
        public const int MaxNameLength = 30;
        public const int MaxTextLength = 500;

        // Client -> Server
        public const string Hello = "HELLO";           // HELLO|clientName
        public const string Search = "SEARCH";         // SEARCH|title / author / ISBN text
        public const string Check = "CHECK";           // CHECK|isbn
        public const string Message = "MSG";           // MSG|text   (server answers with ECHO)
        public const string Ping = "PING";
        public const string Bye = "BYE";

        // Server -> Client
        public const string Welcome = "WELCOME";       // WELCOME|clientId|serverName|clientsConnected
        public const string Results = "RESULTS";       // RESULTS|count|(id|isbn|title|author|copies|available) x count
        public const string Echo = "ECHO";             // ECHO|text
        public const string Pong = "PONG";
        public const string Broadcast = "BROADCAST";   // BROADCAST|from|text
        public const string Availability = "AVAILABILITY"; // AVAILABILITY|bookId|title|available|copies
        public const string Error = "ERROR";           // ERROR|text
        public const string Shutdown = "SHUTDOWN";     // SHUTDOWN|text
        public const string Goodbye = "GOODBYE";       // GOODBYE|text

        public const int FieldsPerBook = 6;

        // ---------- message building / parsing ----------

        public static string Pack(params string[] fields)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append('|');
                sb.Append(Escape(fields[i] ?? ""));
            }
            return sb.ToString();
        }

        public static string[] Unpack(string message)
        {
            List<string> fields = new List<string>();
            StringBuilder current = new StringBuilder();
            foreach (char c in message ?? "")
            {
                if (c == '|')
                {
                    fields.Add(Unescape(current.ToString()));
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }
            fields.Add(Unescape(current.ToString()));
            return fields.ToArray();
        }

        private static string Escape(string text)
        {
            StringBuilder sb = new StringBuilder(text.Length + 8);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '|': sb.Append("\\p"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private static string Unescape(string text)
        {
            if (text.IndexOf('\\') < 0) return text;
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length)
                {
                    i++;
                    switch (text[i])
                    {
                        case 'p': sb.Append('|'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        default: sb.Append(text[i]); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        // ---------- framing over a NetworkStream ----------

        /// <summary>Sends one framed message. Callers must serialise writes per connection.</summary>
        public static async Task WriteFrameAsync(NetworkStream stream, string message, CancellationToken token)
        {
            byte[] payload = Encoding.UTF8.GetBytes(message);
            if (payload.Length > MaxFrameBytes)
                throw new InvalidOperationException("The message is too large to send.");

            byte[] frame = new byte[4 + payload.Length];
            frame[0] = (byte)(payload.Length >> 24);
            frame[1] = (byte)(payload.Length >> 16);
            frame[2] = (byte)(payload.Length >> 8);
            frame[3] = (byte)payload.Length;
            Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

            await stream.WriteAsync(frame, 0, frame.Length, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads one framed message. Returns null when the other side closed the connection
        /// cleanly (between messages). Throws IOException if the connection drops mid-message.
        /// </summary>
        public static async Task<string> ReadFrameAsync(NetworkStream stream, CancellationToken token)
        {
            byte[] header = new byte[4];
            if (!await ReadExactAsync(stream, header, 4, token, true).ConfigureAwait(false))
                return null;

            int length = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (length < 0 || length > MaxFrameBytes)
                throw new IOException("Invalid message length received (" + length + "). The connection will be closed.");

            if (length == 0) return "";

            byte[] payload = new byte[length];
            await ReadExactAsync(stream, payload, length, token, false).ConfigureAwait(false);
            return Encoding.UTF8.GetString(payload, 0, length);
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count,
            CancellationToken token, bool allowCleanClose)
        {
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer, read, count - read, token).ConfigureAwait(false);
                if (n == 0)
                {
                    if (read == 0 && allowCleanClose) return false;   // closed between messages
                    throw new IOException("The connection was closed in the middle of a message.");
                }
                read += n;
            }
            return true;
        }
    }

    /// <summary>Turns low-level network exceptions into messages a user can act on.</summary>
    public static class NetErrors
    {
        public static string Describe(Exception ex)
        {
            if (ex is AggregateException && ((AggregateException)ex).InnerExceptions.Count > 0)
                ex = ((AggregateException)ex).InnerExceptions[0];

            SocketException socket = ex as SocketException;
            if (socket == null && ex.InnerException != null)
                socket = ex.InnerException as SocketException;

            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused:
                        return "Connection refused. The server is not running, or the port number is wrong.";
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                    case SocketError.TryAgain:
                        return "The server address could not be found. Check the address and try again.";
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "The server cannot be reached from this network.";
                    case SocketError.TimedOut:
                        return "The connection timed out. Check the address and port, and that the server is running.";
                    case SocketError.AddressAlreadyInUse:
                        return "That port is already in use by another program. Choose a different port.";
                    case SocketError.AccessDenied:
                        return "Access to that port was denied (a firewall or permissions problem).";
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionAborted:
                    case SocketError.Shutdown:
                        return "The connection was closed by the other side.";
                    default:
                        return "Network error (" + socket.SocketErrorCode + "): " + socket.Message;
                }
            }

            if (ex is TimeoutException) return ex.Message;
            if (ex is ObjectDisposedException) return "The connection is closed.";
            if (ex is IOException) return "Network communication failed: " + ex.Message;
            return ex.Message;
        }
    }

    /// <summary>
    /// Safe way to touch Windows Forms controls from a background Task or thread.
    /// Uses InvokeRequired + BeginInvoke, and never touches a control that is already closed.
    /// </summary>
    public static class UiThread
    {
        public static void Post(Control control, Action action)
        {
            if (control == null || control.IsDisposed || control.Disposing || !control.IsHandleCreated)
                return;

            try
            {
                if (control.InvokeRequired)
                    control.BeginInvoke(action);
                else
                    action();
            }
            catch (ObjectDisposedException ex)
            {
                Trace.WriteLine("UI update skipped, window already closed: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                Trace.WriteLine("UI update skipped, window handle not available: " + ex.Message);
            }
        }
    }
}
