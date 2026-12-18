using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ChatLogger.Helpers;

namespace ChatLogger
{
    static class Program
    {
        public static readonly string BOTNAME = "ChatLogger";

        // Always the version of the running assembly (AssemblyInfo.cs), so it can't get out of sync.
        public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        // Where the program itself lives
        public static readonly string ExecutablePath = Path.GetDirectoryName(Application.ExecutablePath);

        // Where the data lives: %AppData%\ChatLogger (works even when installed in "Program Files")
        public static readonly string DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChatLogger");
        public static readonly string AccountsJsonFile = Path.Combine(DataFolder, "Accounts.json");
        public static readonly string SettingsJsonFile = Path.Combine(DataFolder, "Settings.json");
        public static readonly string SentryFolder = Path.Combine(DataFolder, "Sentry") + Path.DirectorySeparatorChar;
        public static readonly string ChatLogsFolder = Path.Combine(DataFolder, "ChatLogs") + Path.DirectorySeparatorChar;

        [STAThread]
        static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\ChatLogger-sp0ok3r", out createdNew))
            {
                if (!createdNew)
                {
                    // A second copy would log every message twice into the same files
                    MessageBox.Show("ChatLogger is already running.", "ChatLogger", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Directory.CreateDirectory(DataFolder);
                AppLog.Init();
                DataMigration.Run();

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => ReportCrash(e.Exception, false);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception, true);
                TaskScheduler.UnobservedTaskException += (s, e) =>
                {
                    AppLog.Error(e.Exception, "Unobserved task exception");
                    e.SetObserved();
                };

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new Main());
            }
        }

        private static void ReportCrash(Exception ex, bool fatal)
        {
            AppLog.Error(ex, fatal ? "FATAL unhandled exception" : "Unhandled UI exception");
            try
            {
                MessageBox.Show(
                    (fatal ? "ChatLogger has to close because of an unexpected error." : "An unexpected error happened.")
                    + Environment.NewLine + Environment.NewLine
                    + (ex != null ? ex.Message : "Unknown error")
                    + Environment.NewLine + Environment.NewLine
                    + "Details were saved in:" + Environment.NewLine + AppLog.FilePath,
                    "ChatLogger", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception)
            {
            }
        }
    }
}
