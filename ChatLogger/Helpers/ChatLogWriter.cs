using System;
using System.IO;
using System.Text.RegularExpressions;

namespace ChatLogger.Helpers
{
    public static class ChatLogWriter
    {
        private static readonly object Locker = new object();

        public static void Write(string folder, ulong id, string name, string line, string separator)
        {
            lock (Locker)
            {
                Directory.CreateDirectory(folder);

                string[] files = Directory.GetFiles(folder, "[" + id + "]*.txt");
                string path = files.Length > 0
                    ? files[0]
                    : Path.Combine(folder, "[" + id + "] - " + Regex.Replace(name ?? "", "[^A-Za-z0-9 _]", "") + ".txt");

                bool newDay = File.Exists(path) && File.GetLastWriteTime(path).Date != DateTime.Today;
                string prefix = newDay ? separator + Environment.NewLine : "";

                try
                {
                    File.AppendAllText(path, prefix + line + Environment.NewLine);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
                {
                    // Keep the message in a separate file instead of losing it
                    File.AppendAllText(Path.Combine(folder, "unsaved-" + id + ".log"), prefix + line + Environment.NewLine);
                    Console.WriteLine("Could not write to " + path + ": " + ex.Message);
                }
            }
        }
    }
}
