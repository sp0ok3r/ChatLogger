using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using SteamKit2;

namespace ChatLogger.Helpers
{
    // Saves the chat messages that Steam delivers to the log files.
    public class ChatRecorder
    {
        private readonly SteamFriends friends;
        private readonly Func<ulong> accountId;
        private readonly ConcurrentDictionary<ulong, string> groupNames = new ConcurrentDictionary<ulong, string>();
        private readonly ConcurrentDictionary<ulong, bool> resolving = new ConcurrentDictionary<ulong, bool>();

        // text shown in the "history" box, and whether I sent it
        public event Action<string, bool> MessageLogged;

        public ChatRecorder(SteamFriends friends, Func<ulong> accountId)
        {
            this.friends = friends;
            this.accountId = accountId;
        }

        public void OnFriendMsg(SteamFriends.FriendMsgCallback callback)
        {
            if (callback.EntryType != EChatEntryType.ChatMsg) return;

            string friendName = friends.GetFriendPersonaName(callback.Sender);
            Record(null, callback.Sender, friendName, friendName, callback.Message, false);
        }

        public void OnFriendEchoMsg(SteamFriends.FriendMsgEchoCallback callback)
        {
            if (callback.EntryType != EChatEntryType.ChatMsg) return;

            string friendName = friends.GetFriendPersonaName(callback.Recipient);
            Record(null, callback.Recipient, friendName, friends.GetPersonaName(), callback.Message, true);
        }

        public void OnFriendMsgHistory(SteamFriends.FriendMsgHistoryCallback callback)
        {
            if (callback == null || callback.Result != EResult.OK || callback.Messages == null) return;

            ulong accountIdValue = accountId();
            ulong friendId = callback.SteamID.ConvertToUInt64();
            string friendName = friends.GetFriendPersonaName(callback.SteamID);
            if (string.IsNullOrWhiteSpace(friendName)) friendName = friendId.ToString();

            var settings = SettingsStore.Load();
            string folder = Path.Combine(settings.PathLogs, accountIdValue.ToString());
            string[] existingFiles = Directory.Exists(folder)
                ? Directory.GetFiles(folder, "[" + friendId + "]*.txt")
                : new string[0];
            string existing = existingFiles.Length > 0
                ? File.ReadAllText(existingFiles[0])
                : "";

            foreach (var message in callback.Messages)
            {
                if (message == null || string.IsNullOrWhiteSpace(message.Message)) continue;

                ulong senderId = message.SteamID.ConvertToUInt64();
                bool sent = senderId == accountIdValue;
                string author = sent ? friends.GetPersonaName() : friendName;
                string timestamp = message.Timestamp.ToLocalTime().ToString();
                string line = "[" + timestamp + "] " + author + ": " + message.Message;

                if (existing.IndexOf(line, StringComparison.Ordinal) >= 0) continue;

                ChatLogWriter.Write(folder, friendId, friendName, line, settings.Separator);

                if (existingFiles.Length > 0)
                {
                    existing += Environment.NewLine + line;
                }
                else
                {
                    existingFiles = Directory.GetFiles(folder, "[" + friendId + "]*.txt");
                    if (existingFiles.Length > 0)
                    {
                        existing = File.ReadAllText(existingFiles[0]);
                    }
                    else
                    {
                        existing = line;
                    }
                }
            }
        }

        public void OnChatRoomMsg(SteamFriends.ChatMsgCallback callback)
        {
            if (callback.ChatMsgType != EChatEntryType.ChatMsg) return;

            string sender = friends.GetFriendPersonaName(callback.ChatterID);
            Record("Groups", callback.ChatRoomID, GroupName(callback.ChatRoomID), sender, callback.Message, false);
        }

        // Looking the name up is a web request, so it must not block the Steam callbacks:
        // the first message of a group uses a placeholder, the name is cached for the next ones.
        private string GroupName(ulong id)
        {
            string name;
            if (groupNames.TryGetValue(id, out name)) return name;

            if (resolving.TryAdd(id, true))
            {
                Task.Run(() =>
                {
                    try
                    {
                        string resolved = Extensions.ResolveGroupName(id);
                        groupNames[id] = string.IsNullOrWhiteSpace(resolved) ? "Group" : resolved;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error(ex, "Could not get the name of a group chat");
                        groupNames[id] = "Group";
                    }
                });
            }
            return "Group";
        }

        private void Record(string subFolder, ulong id, string fileName, string author, string message, bool sent)
        {
            try
            {
                var settings = SettingsStore.Load();
                string folder = Path.Combine(settings.PathLogs, accountId().ToString());
                if (subFolder != null) folder = Path.Combine(folder, subFolder);

                ChatLogWriter.Write(folder, id, fileName, "[" + DateTime.Now + "] " + author + ": " + message, settings.Separator);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Could not save a chat message");
            }

            try
            {
                var handler = MessageLogged;
                if (handler != null)
                {
                    handler("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + (author ?? "").Replace(":", "") + ": " + message, sent);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "MessageLogged handler failed");
            }
        }
    }
}
