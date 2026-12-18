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
