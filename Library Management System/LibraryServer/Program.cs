using System;
using System.Configuration;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;
using LibraryServer.Data;

namespace LibraryServer
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, e) =>
                MessageBox.Show(e.Exception.Message, "Library Server", MessageBoxButtons.OK, MessageBoxIcon.Error);
            TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                Trace.WriteLine("Unobserved task error: " + e.Exception);
                e.SetObserved();
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            BookRepository repository;
            try
            {
                repository = new BookRepository();
            }
            catch (ConfigurationErrorsException ex)
            {
                MessageBox.Show(ex.Message, "Library Server", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Application.Run(new ServerForm(repository));
        }
    }
}
