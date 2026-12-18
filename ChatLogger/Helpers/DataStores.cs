using System;
using System.IO;
using ChatLogger.User2Json;
using ChatLogger.UserSettings;
using Newtonsoft.Json;

namespace ChatLogger.Helpers
{
    internal static class JsonFile
    {
        // Write to a temp file first, then swap it in: a crash can't leave a half-written file.
        public static void WriteAtomic(string path, string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (IOException)
            {
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }

        // Keeps the unreadable file as a backup and returns its new name
        public static string BackupCorrupt(string path)
        {
            string backup = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            try { File.Move(path, backup); } catch (Exception) { backup = null; }
            return backup;
        }
    }

    // Settings.json: cached in memory, re-read only when the file changes.
    // Load() returns a fresh copy, so changing it does nothing until Save().
    public static class SettingsStore
    {
        private static readonly object Locker = new object();
        private static string cachedJson;
        private static DateTime cachedStamp;

        // Set when the file was unreadable and was replaced by defaults (the old file is kept as a backup)
        public static string RecoveredBackup { get; private set; }

        public static ChatLoggerSettings Load()
        {
            lock (Locker)
            {
                ChatLoggerSettings settings = null;
                try
                {
                    if (File.Exists(Program.SettingsJsonFile))
                    {
                        DateTime stamp = File.GetLastWriteTimeUtc(Program.SettingsJsonFile);
                        if (cachedJson == null || stamp != cachedStamp)
                        {
                            cachedJson = File.ReadAllText(Program.SettingsJsonFile);
                            cachedStamp = stamp;
                        }
                        settings = JsonConvert.DeserializeObject<ChatLoggerSettings>(cachedJson);
                    }
                }
                catch (JsonException ex)
                {
                    RecoveredBackup = JsonFile.BackupCorrupt(Program.SettingsJsonFile);
                    AppLog.Error(ex, "Settings.json is corrupt, backup: " + RecoveredBackup);
                    cachedJson = null;
                }

                if (settings == null)
                {
                    settings = JsonConvert.DeserializeObject<ChatLoggerSettings>("{}"); // class defaults
                    SaveLocked(settings);
                }

                if (string.IsNullOrWhiteSpace(settings.PathLogs)) settings.PathLogs = Program.ChatLogsFolder;
                return settings;
            }
        }

        public static void Save(ChatLoggerSettings settings)
        {
            lock (Locker) { SaveLocked(settings); }
        }

        // Read, change and save in one step, so two threads can't overwrite each other
        public static void Update(Action<ChatLoggerSettings> change)
        {
            lock (Locker)
            {
                var settings = Load();
                change(settings);
                SaveLocked(settings);
            }
        }

        private static void SaveLocked(ChatLoggerSettings settings)
        {
            string json = JsonConvert.SerializeObject(settings, Formatting.Indented);
            JsonFile.WriteAtomic(Program.SettingsJsonFile, json);
            cachedJson = json;
            cachedStamp = File.GetLastWriteTimeUtc(Program.SettingsJsonFile);
        }
    }

    // Accounts.json
    public static class AccountStore
    {
        private static readonly object Locker = new object();

        public static string RecoveredBackup { get; private set; }

        public static RootObject Load()
        {
            lock (Locker)
            {
                RootObject root = null;
                try
                {
                    if (File.Exists(Program.AccountsJsonFile))
                    {
                        root = JsonConvert.DeserializeObject<RootObject>(File.ReadAllText(Program.AccountsJsonFile));
                    }
                }
                catch (JsonException ex)
                {
                    RecoveredBackup = JsonFile.BackupCorrupt(Program.AccountsJsonFile);
                    AppLog.Error(ex, "Accounts.json is corrupt, backup: " + RecoveredBackup);
                }

                if (root == null)
                {
                    root = new RootObject();
                    root.Accounts = new System.Collections.Generic.List<UserAccounts>();
                    SaveLocked(root);
                }
                if (root.Accounts == null) root.Accounts = new System.Collections.Generic.List<UserAccounts>();
                return root;
            }
        }

        public static void Save(RootObject root)
        {
            lock (Locker) { SaveLocked(root); }
        }

        public static void Update(Action<RootObject> change)
        {
            lock (Locker)
            {
                var root = Load();
                change(root);
                SaveLocked(root);
            }
        }

        private static void SaveLocked(RootObject root)
        {
            JsonFile.WriteAtomic(Program.AccountsJsonFile, JsonConvert.SerializeObject(root, Formatting.Indented));
        }
    }
}
