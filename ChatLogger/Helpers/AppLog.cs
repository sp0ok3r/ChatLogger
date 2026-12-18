using System;
using System.IO;
using System.Text;

namespace ChatLogger.Helpers
{
    // One log file for the whole app: %AppData%\ChatLogger\logs\chatlogger.log
    // After Init(), everything written with Console.WriteLine ends up here too.
    // Never log passwords, tokens or the text of chat messages.
    public static class AppLog
    {
        private const long MaxBytes = 5 * 1024 * 1024;
        private static readonly object Locker = new object();
        private static string path;
        private static TextWriter originalOut;
        private static int writes;

        public static string FilePath => path;

        public static void Init()
        {
            try
            {
                string dir = Path.Combine(Program.DataFolder, "logs");
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, "chatlogger.log");

                originalOut = Console.Out;
                Console.SetOut(new LogWriter());

                Info("=== ChatLogger {0} started ({1}) ===", Program.Version, Environment.OSVersion);
            }
            catch (Exception)
            {
                // logging must never stop the app from starting
            }
        }

        public static void Info(string message) { Write("INFO", message); }
        public static void Info(string format, params object[] args) { Write("INFO", Format(format, args)); }
        public static void Warn(string message) { Write("WARN", message); }
        public static void Error(Exception ex, string context) { Write("ERROR", context + ": " + ex); }

        private static string Format(string format, object[] args)
        {
            try { return args == null || args.Length == 0 ? format : string.Format(format, args); }
            catch (FormatException) { return format; }
        }

        internal static void Write(string level, string message)
        {
            if (path == null) return;
            try
            {
                lock (Locker)
                {
                    if (++writes % 100 == 0 && File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    {
                        File.Copy(path, path + ".old", true);
                        File.Delete(path);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + level + " " + message + Environment.NewLine);
                }
            }
            catch (Exception)
            {
                // ignore: can't log a logging problem
            }
        }

        // Replaces Console.Out so that old Console.WriteLine calls land in the log file
        private class LogWriter : TextWriter
        {
            private readonly StringBuilder line = new StringBuilder();
            public override Encoding Encoding => Encoding.UTF8;

            public override void Write(char value)
            {
                lock (line)
                {
                    if (value == '\n')
                    {
                        string text = line.ToString();
                        line.Clear();
                        AppLog.Write("LOG", text);
#if DEBUG
                        try { originalOut?.WriteLine(text); } catch (Exception) { }
#endif
                    }
                    else if (value != '\r')
                    {
                        line.Append(value);
                    }
                }
            }

            public override void Write(string value)
            {
                if (value == null) return;
                foreach (char c in value) Write(c);
            }
        }
    }
}
