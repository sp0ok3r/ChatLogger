using System;
using System.IO;
using ChatLogger.User2Json;

namespace ChatLogger.Helpers
{
    // Older versions kept their data next to the .exe. Move it to %AppData%\ChatLogger once.
    public static class DataMigration
    {
        public static void Run()
        {
            try
            {
                string oldRoot = Program.ExecutablePath;
                if (Same(oldRoot, Program.DataFolder)) return;

                string marker = Path.Combine(Program.DataFolder, ".migrated");
                if (File.Exists(marker)) return;

                string oldLogs = Path.Combine(oldRoot, "ChatLogs");

                MoveFile(Path.Combine(oldRoot, "Accounts.json"), Program.AccountsJsonFile);
                MoveFile(Path.Combine(oldRoot, "Settings.json"), Program.SettingsJsonFile);
                MoveDirectory(Path.Combine(oldRoot, "Sentry"), Program.SentryFolder);
                MoveDirectory(oldLogs, Program.ChatLogsFolder);

                // If the logs folder was the default one, point the setting at the new place
                if (File.Exists(Program.SettingsJsonFile))
                {
                    var settings = SettingsStore.Load();
                    if (Same(settings.PathLogs, oldLogs))
                    {
                        settings.PathLogs = Program.ChatLogsFolder;
                        SettingsStore.Save(settings);
                    }
                }

                File.WriteAllText(marker, DateTime.Now.ToString("o"));
                AppLog.Info("Data moved from {0} to {1}", oldRoot, Program.DataFolder);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Moving the data to AppData failed (the old files are untouched)");
            }
        }

        private static bool Same(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }

        private static void MoveFile(string from, string to)
        {
            if (!File.Exists(from) || File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(from, to);
        }

        private static void MoveDirectory(string from, string to)
        {
            if (!Directory.Exists(from)) return;

            // Copy first and delete the original only when everything was copied
            if (CopyDirectory(from, to)) Directory.Delete(from, true);
        }

        private static bool CopyDirectory(string from, string to)
        {
            bool ok = true;
            Directory.CreateDirectory(to);

            foreach (string file in Directory.GetFiles(from))
            {
                string target = Path.Combine(to, Path.GetFileName(file));
                if (File.Exists(target)) continue; // never overwrite newer data
                try { File.Copy(file, target); }
                catch (Exception ex) { ok = false; AppLog.Error(ex, "Could not copy " + file); }
            }

            foreach (string dir in Directory.GetDirectories(from))
            {
                if (!CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)))) ok = false;
            }
            return ok;
        }
    }
}
