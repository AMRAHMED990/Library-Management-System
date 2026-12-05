using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Library_Manegement_System
{
    /// <summary>
    /// Writes errors and background-operation events to Logs\app.log next to the program.
    /// Several threads can log at the same time (UI thread, worker Tasks, the dashboard monitor),
    /// so the file is protected with a lock: lines never get mixed together.
    /// </summary>
    public static class AppLog
    {
        private static readonly object sync = new object();
        private static readonly string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
        private static readonly string path = Path.Combine(folder, "app.log");

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Error(string context, Exception ex)
        {
            Write("ERROR", context + ": " + ex.GetType().Name + " - " + ex.Message);
        }

        private static void Write(string level, string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + level + "] [thread "
                + Thread.CurrentThread.ManagedThreadId + "] " + message + Environment.NewLine;

            Trace.Write(line);
            lock (sync)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
                catch (IOException ex)
                {
                    Trace.WriteLine("Could not write to the log file: " + ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    Trace.WriteLine("No permission to write the log file: " + ex.Message);
                }
            }
        }
    }
}
