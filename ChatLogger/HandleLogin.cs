using SteamKit2;
using SteamKit2.Internal;
using SteamKit2.Authentication;
using System.Threading.Tasks;
using System.IO;
using System;
using ChatLogger.UserSettings;
using Newtonsoft.Json;
using ChatLogger.Helpers;
using ChatLogger.User2Json;
using System.Linq;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Threading;
using MercuryBOT.FriendsList;
using System.Data;


/*
 * 
 *          todo
 *  se trocar de conta o chatlogger nao faz folder novo com o nome da conta
 * 
 * guardar msgs de groups
 * 
 * 
 */


namespace ChatLogger
{
    public class HandleLogin
    {

        public static List<SteamID> Friends { get; private set; }

        public static string UserPersonaName, UserCountry, CurrentUsername;
        public static int CurrentPersonaState = 1;

        public static bool updateFriendsStatus = false;


        public static bool ChatLogger = false;
        private static EResult LastLogOnResult;

        public static bool IsLoggedIn { get; private set; }
        public static bool isRunning = false;

        public static string user, pass;
        public string getGuardData;

        public static string authCode, twoFactorAuth;
        public static string steamID, LastMessageReceived, LastMessageSent;

        public static ulong CurrentSteamID = 0;

        public static string AvatarPrefix = "https://cdn.akamai.steamstatic.com/steamcommunity/public/images/avatars/";
        public static string AvatarSuffix = "_full.jpg";

        public static string avatar;
        public static string LastErrorLogin = "";

        public ClientPlayerNicknameListHandler SteamNicknames;
        //private WebAuthenticator _webAuthenticator = new WebAuthenticator();

        private SteamClient steamClient;

        // Auto-reconnect state
        private volatile bool wantOnline;
        private static volatile bool reconnecting;
        public static bool IsReconnecting => reconnecting;
        private volatile EResult lastLogonResult;
        private string lastAccountName;
        private uint lastLoginId;
        private CallbackManager manager;
        private SteamUser steamUser;
        // private SteamFriends steamFriends;
        private SteamUnifiedMessages steamUnified;

        public static SteamFriends steamFriends { get; set; }
        // TaskCompletionSource to manage the state of the connection
        private TaskCompletionSource<bool> _connectionCompletionSource;


        Dictionary<ulong, string> PlayerNicknames = new Dictionary<ulong, string>();

        public HandleLogin()
        {
#if DEBUG
            DebugLog.AddListener(new MyListener());
            DebugLog.Enabled = true;
#endif

            // Initialize Steam client and related components
            var config = SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket));
            steamClient = new SteamClient(config);
            manager = new CallbackManager(steamClient);
            steamUnified = steamClient.GetHandler<SteamUnifiedMessages>();


            // Subscribe to necessary callbacks
            manager.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
            manager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);

            steamUser = steamClient.GetHandler<SteamUser>();
            manager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
            manager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);
            manager.Subscribe<SteamUser.AccountInfoCallback>(OnAccountInfo);

            steamFriends = steamClient.GetHandler<SteamFriends>();
            manager.Subscribe<SteamFriends.PersonaStateCallback>(OnPersonaState);

            manager.Subscribe<SteamFriends.FriendMsgCallback>(OnFriendMsg);
            manager.Subscribe<SteamFriends.FriendMsgEchoCallback>(OnFriendEchoMsg);
            manager.Subscribe<SteamFriends.ChatMsgCallback>(OnChatRoomMsg);
            manager.Subscribe<SteamFriends.ChatRoomInfoCallback>(OnChatRoomInfo);

            manager.Subscribe<SteamFriends.FriendsListCallback>(OnFriendsList);


            steamClient.AddHandler(new ClientPlayerNicknameListHandler());
            SteamNicknames = steamClient.GetHandler<ClientPlayerNicknameListHandler>();


            manager.Subscribe<SteamUnifiedMessages.ServiceMethodNotification>(OnServiceMethod);
            manager.Subscribe<SteamUnifiedMessages.ServiceMethodResponse>(OnMethodResponse);

            // Start running the callback manager in a background task
            Task.Run(() => RunCallbackManager());
        }

        public async Task StartLogin(string username, string password)
        {
            if (reconnecting) return; // already trying to get back online

            // Other methods (saved state, expired token) rely on this field.
            HandleLogin.user = username;
            CurrentUsername = username;

            try
            {
                bool connected = steamClient.IsConnected;

                for (int attempt = 1; !connected && attempt <= 5; attempt++)
                {
                    _connectionCompletionSource = new TaskCompletionSource<bool>();
                    steamClient.Connect();
                    connected = await WaitForSteamConnectionAsync(TimeSpan.FromSeconds(10));
                    Console.WriteLine($"Connection attempt {attempt}: {(connected ? "OK" : "failed")}");
                }

                if (!connected)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Failed to connect to Steam. (Maybe Steam maintenance..)");
                    return;
                }

                string accountName = username;
                string token;
                lastLoginId = (uint)(new Random().Next(10000, 10000000));

                if (TokenStore.Exists(username))
                {
                    token = TokenStore.Load(username);
                }
                else
                {
                    var authSession = await steamClient.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
                    {
                        Username = username,
                        Password = password,
                        Authenticator = new DeviceAuth(),
                        IsPersistentSession = true,
                    });

                    var pollResponse = await authSession.PollingWaitForResultAsync();
                    accountName = pollResponse.AccountName;
                    token = pollResponse.RefreshToken;
                    TokenStore.Save(username, token);
                }

                lastAccountName = accountName;
                ForgetPassword(username);

                steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = accountName,
                    AccessToken = token,
                    ShouldRememberPassword = true,
                    LoginID = lastLoginId,
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Login failed: {ex.Message}");
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login failed: " + ex.Message);
            }
        }

        // The token replaces the password, so don't keep it on disk.
        private static void ForgetPassword(string username)
        {
            var settings = JsonConvert.DeserializeObject<RootObject>(File.ReadAllText(Program.AccountsJsonFile));
            var account = settings.Accounts.Find(a => a.username == username);
            if (account == null) return;

            account.password = "";
            File.WriteAllText(Program.AccountsJsonFile, JsonConvert.SerializeObject(settings, Formatting.Indented));
        }

        private void OnConnected(SteamClient.ConnectedCallback callback)
        {
            Console.WriteLine("Connected to Steam!");
            _connectionCompletionSource?.TrySetResult(true);
        }

        private void OnPersonaState(SteamFriends.PersonaStateCallback callback)
        {
            if (callback == null)
            {
                return;
            }


            if (updateFriendsStatus && callback.FriendID.ConvertToUInt64().ToString().Substring(0, 1) == "7")
            {

                Console.WriteLine(callback.FriendID.ConvertToUInt64() + "~state:" + callback.State.ToString());

                var status = callback.State;
                var sid = callback.FriendID;
                ListFriends.UpdateStatus(sid, status.ToString());
            }


            if (callback.FriendID == CurrentSteamID)
            {
                string avatarHash = null;

                if ((callback.AvatarHash != null) && (callback.AvatarHash.Length > 0) && callback.AvatarHash.Any(singleByte => singleByte != 0))
                {
                    avatarHash = BitConverter.ToString(callback.AvatarHash).Replace("-", "").ToLowerInvariant();

                    if (string.IsNullOrEmpty(avatarHash) || avatarHash.All(singleChar => singleChar == '0'))
                    {
                        avatarHash = null;
                    }
                }
            }
        }




        private void OnDisconnected(SteamClient.DisconnectedCallback callback)
        {
            Console.WriteLine($"Disconnected from Steam. UserInitiated: {callback.UserInitiated}");
            IsLoggedIn = false;
            _connectionCompletionSource?.TrySetResult(false);

            if (wantOnline && !reconnecting)
            {
                reconnecting = true;
                Task.Run(ReconnectLoop);
            }
        }

        // Called when Windows wakes up: the old connection is usually dead.
        public void OnResume()
        {
            if (wantOnline && IsLoggedIn) steamClient.Disconnect();
        }

        private async Task ReconnectLoop()
        {
            int delaySeconds = 5;
            try
            {
                while (wantOnline)
                {
                    if (lastLogonResult == EResult.RateLimitExceeded || lastLogonResult == EResult.AccountLoginDeniedThrottle)
                    {
                        delaySeconds = 1800; // Steam is throttling us: wait 30 minutes
                    }

                    Console.WriteLine($"Reconnecting in {delaySeconds}s...");
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                    delaySeconds = Math.Min(delaySeconds * 2, 60);

                    if (!wantOnline || IsLoggedIn) break;

                    try
                    {
                        if (!steamClient.IsConnected)
                        {
                            _connectionCompletionSource = new TaskCompletionSource<bool>();
                            steamClient.Connect();
                            if (!await WaitForSteamConnectionAsync(TimeSpan.FromSeconds(10))) continue;
                        }

                        steamUser.LogOn(new SteamUser.LogOnDetails
                        {
                            Username = lastAccountName,
                            AccessToken = TokenStore.Load(CurrentUsername),
                            ShouldRememberPassword = true,
                            LoginID = lastLoginId,
                        });

                        for (int i = 0; i < 40 && wantOnline && !IsLoggedIn && steamClient.IsConnected; i++)
                        {
                            await Task.Delay(500);
                        }

                        if (IsLoggedIn) break;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Reconnect attempt failed: " + ex.Message);
                    }
                }
            }
            finally
            {
                reconnecting = false;
            }
        }

        private void OnLoggedOn(SteamUser.LoggedOnCallback callback)
        {
            lastLogonResult = callback.Result;
            if (callback.Result == EResult.OK)
            {

                //new Thread(() =>
                //{
                //    while (true)
                //    {
                //        if (showFriends != null)
                //        {
                //            var numFriendsDisplayed = showFriends.GetNumFriendsDisplayed();
                //            var numSteamFriendCount = steamFriends.GetFriendCount();
                //            if (numFriendsDisplayed != -1 && numFriendsDisplayed != ListFriends.Get().Count)
                //            {
                //                LoadFriends();
                //                showFriends.UpdateFriendsHTML();
                //            }
                //            System.Threading.Thread.Sleep(10000);
                //        }

                //    }
                //}).Start();


                Console.WriteLine("[" + Program.BOTNAME + "] - Successfully logged on!");
                LastErrorLogin = "ok";
                steamID = steamUser.SteamID.ConvertToUInt64().ToString();

                CurrentSteamID = steamUser.SteamID.ConvertToUInt64();
                UserCountry = callback.IPCountryCode;

                // LoadFriends();

                IsLoggedIn = true;
                wantOnline = true;
                var ListUserSettings = JsonConvert.DeserializeObject<RootObject>(File.ReadAllText(Program.AccountsJsonFile));
                foreach (var a in ListUserSettings.Accounts)
                {
                    if (a.username == user)
                    {
                        steamFriends.SetPersonaState(Extensions.statesList[a.LoginState]);
                        a.LastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                        CurrentPersonaState = a.LoginState;
                    }
                }
                File.WriteAllText(Program.AccountsJsonFile, JsonConvert.SerializeObject(ListUserSettings, Formatting.Indented));
            }
            else
            {
                Console.WriteLine("Unable to logon to Steam: {0} / {1}", callback.Result, callback.ExtendedResult);
                _connectionCompletionSource?.TrySetResult(false);
                LastErrorLogin = "Unable to logon to Steam: " + callback.Result + " / " + callback.ExtendedResult;

                if (!reconnecting)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", callback.Result + " / " + callback.ExtendedResult);
                }

                if (user != null && (callback.Result == EResult.Expired || callback.Result == EResult.Revoked
                    || callback.Result == EResult.AccessDenied || callback.Result == EResult.InvalidPassword))
                {
                    wantOnline = false; // the token is no good, retrying would fail forever
                    TokenStore.Delete(user);
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login session expired. Add the password again and log in.");
                }
            }
        }

        private void OnLoggedOff(SteamUser.LoggedOffCallback callback)
        {
            Console.WriteLine($"Logged off from Steam: {callback.Result}");
            if (callback.Result == EResult.LoggedInElsewhere || callback.Result == EResult.LogonSessionReplaced)
            {
                wantOnline = false; // another client took over; don't fight it
            }
            _connectionCompletionSource?.TrySetResult(false);
        }

        // Utility method to wait for the connection
        private async Task<bool> WaitForSteamConnectionAsync(TimeSpan timeout)
        {
            var completedTask = await Task.WhenAny(_connectionCompletionSource.Task, Task.Delay(timeout));
            return completedTask == _connectionCompletionSource.Task && _connectionCompletionSource.Task.Result;
        }

        // Utility method to run the callback manager
        private void RunCallbackManager()
        {
            while (true)
            {
                try
                {
                    manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Callback error: " + ex);
                }
            }
        }

        private void OnAccountInfo(SteamUser.AccountInfoCallback callback)
        {
            UserPersonaName = callback.PersonaName;
            UserCountry = callback.Country;
        }

        private void OnFriendMsg(SteamFriends.FriendMsgCallback callback)
        {
            if (callback.EntryType != EChatEntryType.ChatMsg) return;

            string friendName = steamFriends.GetFriendPersonaName(callback.Sender);
            LastMessageReceived = Preview(friendName, callback.Message);
            Log(null, callback.Sender, friendName, friendName, callback.Message);
        }

        private void OnFriendEchoMsg(SteamFriends.FriendMsgEchoCallback callback)
        {
            if (callback.EntryType != EChatEntryType.ChatMsg) return;

            string friendName = steamFriends.GetFriendPersonaName(callback.Recipient);
            string myName = steamFriends.GetPersonaName();
            LastMessageSent = Preview(myName, callback.Message);
            Log(null, callback.Recipient, friendName, myName, callback.Message);
        }

        private void OnChatRoomMsg(SteamFriends.ChatMsgCallback callback)
        {
            if (callback.ChatMsgType != EChatEntryType.ChatMsg) return;

            string groupName;
            try
            {
                groupName = Extensions.ResolveGroupName(callback.ChatRoomID);
            }
            catch (Exception)
            {
                groupName = "Group";
            }

            string sender = steamFriends.GetFriendPersonaName(callback.ChatterID);
            LastMessageReceived = Preview(sender, callback.Message);
            Log("Groups", callback.ChatRoomID, groupName, sender, callback.Message);
        }

        private static string Preview(string name, string message)
        {
            return "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + (name ?? "").Replace(":", "") + ": " + message;
        }

        private void Log(string subFolder, ulong id, string fileName, string author, string message)
        {
            var settings = JsonConvert.DeserializeObject<ChatLoggerSettings>(File.ReadAllText(Program.SettingsJsonFile));
            string folder = Path.Combine(settings.PathLogs, steamClient.SteamID.ConvertToUInt64().ToString());
            if (subFolder != null) folder = Path.Combine(folder, subFolder);

            ChatLogWriter.Write(folder, id, fileName, "[" + DateTime.Now + "] " + author + ": " + message, settings.Separator);
        }


        private void OnChatRoomInfo(SteamFriends.ChatRoomInfoCallback callback)
        {
        }


        public static string GetAvatarLink(ulong steamid)
        {
            try
            {
                string SHA1 = BitConverter.ToString(steamFriends.GetFriendAvatar(steamid)).Replace("-", "").ToLower();

                string PreURL = SHA1.Substring(1, 2);
                return AvatarPrefix + PreURL + "/" + SHA1 + AvatarSuffix;
            }
            catch (Exception)
            {
                return Extensions.ResolveAvatar(steamid.ToString());
            }
        }

        public static void GetPersonaName(ulong steamid)
        {
            //  return steamFriends.GetFriendPersonaName((SteamID)steamid);
        }



        private void OnFriendsList(SteamFriends.FriendsListCallback obj)
        {
            LoadFriends();

            Console.WriteLine("[" + Program.BOTNAME + "] Recorded steam friends : {0}", steamFriends.GetFriendCount());
        }

        public void CreateFriendsListIfNecessary()
        {
            if (Friends != null)
                return;

            Friends = new List<SteamID>();
            for (int i = 0; i < steamFriends.GetFriendCount(); i++)
            {

                SteamID allfriends = steamFriends.GetFriendByIndex(i);
                var id = allfriends.ConvertToUInt64().ToString();
                if (id.StartsWith("7") && allfriends.ConvertToUInt64() != 0 && steamFriends.GetFriendRelationship(allfriends.ConvertToUInt64()) == EFriendRelationship.Friend)
                {
                    Friends.Add(allfriends.ConvertToUInt64());
                }
            }
        }


        public void RequestFriendInfo(IEnumerable<SteamID> steamIdList, EClientPersonaStateFlag requestedInfo = EClientPersonaStateFlag.Status)
        {
            if (steamIdList == null)
            {
                throw new ArgumentNullException(nameof(steamIdList));
            }


            var request = new ClientMsgProtobuf<CMsgClientRequestFriendData>(EMsg.ClientRequestFriendData);

            request.Body.friends.AddRange(steamIdList.Select(sID => sID.ConvertToUInt64()));
            request.Body.persona_state_requested = (uint)requestedInfo;

            steamClient.Send(request);

        }

        public static void LoadFriends()
        {
            ListFriends.Clear();
            //List<SteamID> steamIdList = new List<SteamID>();
            var steamListFriends = new List<SteamID>();
            Console.WriteLine("[" + Program.BOTNAME + "] - Loading all friends...");
            for (int index = 0; index < steamFriends.GetFriendCount(); index++)
            {
                steamListFriends.Add(steamFriends.GetFriendByIndex(index));
                Thread.Sleep(25);
            }

            for (int index = 0; index < steamListFriends.Count; index++)
            {
                SteamID steamId = steamListFriends[index];
                if (steamFriends.GetFriendRelationship(steamId) == EFriendRelationship.Friend)
                {
                    string friendPersonaName = steamFriends.GetFriendPersonaName(steamId);
                    // string Relationship = steamFriends.GetFriendRelationship(steamId).ToString();
                    string Relationship = "gamer1";
                    // string status = steamFriends.GetFriendPersonaState(steamId).ToString();
                    string status = "";


                    //string statis = 
                    ListFriends.Add(friendPersonaName, (ulong)steamId, Relationship, status);
                    steamFriends.RequestFriendInfo(steamId, EClientPersonaStateFlag.Status);

                }
            }
            updateFriendsStatus = true;
            Console.WriteLine("Done! {0} friends.", ListFriends.Get().Count);
            //  FriendsLoaded = true;
        }

        private void OnServiceMethod(SteamUnifiedMessages.ServiceMethodNotification notification)
        {
            if (notification == null)
            {
                //nameof(notification);

                return;
            }

            //manager.SubscribeServiceNotification<ChatRoomClient, CChatRoom_IncomingChatMessage_Notification>(OnIncomingChatMessage);
            switch (notification.MethodName)
            {
                case "ChatRoomClient.NotifyIncomingChatMessage#1":
                    OnIncomingChatMessage((CChatRoom_IncomingChatMessage_Notification)notification.Body);

                    break;
            }
        }

        private void OnIncomingChatMessage(CChatRoom_IncomingChatMessage_Notification notification)
        {
            if (notification == null)
            {

                return;
            }



            string message;

            // Prefer to use message without bbcode, but only if it's available
            if (!string.IsNullOrEmpty(notification.message_no_bbcode))
            {
                message = notification.message_no_bbcode;
            }
            else if (!string.IsNullOrEmpty(notification.message))
            {
                message = UnEscape(notification.message);
            }
            else
            {
                return;
            }

            // ArchiLogger.LogChatMessage(false, message, notification.chat_group_id, notification.chat_id, notification.steamid_sender);
            //  if ((notification.chat_group_id != MasterChatGroupID) || (BotConfig.OnlineStatus == EPersonaState.Offline))
            //  {
            //     return;
            //   }

            // await HandleMessage(notification.chat_group_id, notification.chat_id, notification.steamid_sender, message).ConfigureAwait(false);            
            Console.WriteLine(notification.chat_group_id + notification.chat_id + notification.steamid_sender);

        }


        static void OnMethodResponse(SteamUnifiedMessages.ServiceMethodResponse callback)
        {
            if (callback.Result != EResult.OK)
            {
                Console.WriteLine($"Unified service request failed with {callback.Result}");
                return;
            }



        }


        private static string UnEscape(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return null;
            }
            return message.Replace("\\[", "[").Replace("\\\\", "\\");
        }


        public void Logout()
        {
            wantOnline = false;
            user = null;
            isRunning = false;
            IsLoggedIn = false;
            steamUser.LogOff();
            CurrentPersonaState = 0;
            CurrentUsername = null;
            //DisconnectedCounter = 0;
        }
    }
    class MyListener : IDebugListener
    {
        public void WriteLine(string category, string msg)
        {
            // this function will be called when internal steamkit components write to the debuglog

            // for this example, we'll print the output to the console
            Console.WriteLine("MyListener - {0}: {1}", category, msg);
            lock (this)
            {
                string path = Path.Combine(Program.ExecutablePath, "logs.txt");
                if (File.Exists(path) && new FileInfo(path).Length > 5 * 1024 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now + "  " + category + msg + Environment.NewLine);
            }
        }
    }
}