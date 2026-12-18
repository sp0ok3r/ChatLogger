using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChatLogger.Helpers;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

/*
 * todo
 *  - when switching accounts the logs go to a folder with the new account's SteamID (already the case);
 *    a folder with the account name would be friendlier
 *  - save group chat messages (see OnIncomingChatMessage)
 */

namespace ChatLogger
{
    // Everything about the connection to Steam: connect, log in, reconnect, log out.
    // Saving the chat messages is done by ChatRecorder; the UI listens to the events.
    public class HandleLogin
    {
        private const string AvatarBase = "https://avatars.akamai.steamstatic.com/";
        private const string AvatarSuffix = "_full.jpg";

        // ---- What the UI reads ----
        public static string UserPersonaName, UserCountry, CurrentUsername, steamID;
        public static ulong CurrentSteamID;
        public static bool IsLoggedIn { get; private set; }
        public static bool IsReconnecting => reconnecting && wantOnline;

        // True while a login is being set up or waiting for Steam's answer (the UI keeps the login button disabled)
        public static bool IsConnecting => loginRunning == 1 || awaitingLogon;
        public static SteamFriends steamFriends { get; private set; }

        // The UI can react to these instead of polling.
        // Both can be raised from a background thread: use BeginInvoke in the handler.
        public event EventHandler StateChanged;
        public event Action<string, bool> MessageLogged;

        private static string loginUser;
        private static volatile bool reconnecting;
        private static int loginRunning;
        private static byte[] ownAvatarHash;
        private CancellationTokenSource reconnectCts;
        private static volatile bool awaitingLogon;

        private readonly SteamClient steamClient;
        private readonly CallbackManager manager;
        private readonly SteamUser steamUser;
        private readonly SteamUnifiedMessages steamUnified;
        private readonly ChatRecorder recorder;

        private TaskCompletionSource<bool> connectionCompletionSource;
        private static volatile bool wantOnline;
        private volatile EResult lastLogonResult;
        private string lastAccountName;
        private uint lastLoginId;

        public HandleLogin()
        {
#if DEBUG
            DebugLog.AddListener(new SteamKitLogListener());
            DebugLog.Enabled = true;
#endif

            var config = SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket));
            steamClient = new SteamClient(config);
            manager = new CallbackManager(steamClient);
            steamUnified = steamClient.GetHandler<SteamUnifiedMessages>();
            steamUser = steamClient.GetHandler<SteamUser>();
            steamFriends = steamClient.GetHandler<SteamFriends>();

            recorder = new ChatRecorder(steamFriends, () => steamUser.SteamID != null ? steamUser.SteamID.ConvertToUInt64() : CurrentSteamID);
            recorder.MessageLogged += (text, sent) =>
            {
                var handler = MessageLogged;
                if (handler != null) handler(text, sent);
            };

            manager.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
            manager.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);
            manager.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
            manager.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);
            manager.Subscribe<SteamUser.AccountInfoCallback>(OnAccountInfo);
            manager.Subscribe<SteamFriends.PersonaStateCallback>(OnPersonaState);

            manager.Subscribe<SteamFriends.FriendMsgCallback>(recorder.OnFriendMsg);
            manager.Subscribe<SteamFriends.FriendMsgEchoCallback>(recorder.OnFriendEchoMsg);
            manager.Subscribe<SteamFriends.ChatMsgCallback>(recorder.OnChatRoomMsg);

            manager.Subscribe<SteamUnifiedMessages.ServiceMethodNotification>(OnServiceMethod);

            Task.Factory.StartNew(RunCallbackManager, TaskCreationOptions.LongRunning);
        }

        private void RaiseStateChanged()
        {
            try
            {
                var handler = StateChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "StateChanged handler failed");
            }
        }

        // ---------------- Logging in ----------------

        // password can be null when a saved login (token) exists
        public async Task StartLogin(string username, string password)
        {
            if (reconnecting && wantOnline) return; // already trying to get back online
            if (Interlocked.Exchange(ref loginRunning, 1) == 1) return; // a login is already running

            try
            {
                await StartLoginCore(username, password);
            }
            finally
            {
                Interlocked.Exchange(ref loginRunning, 0);
                RaiseStateChanged(); // lets the window enable the login button again
            }
        }

        private async Task StartLoginCore(string username, string password)
        {
            if (IsLoggedIn) return;

            loginUser = username;
            CurrentUsername = username;
            ownAvatarHash = null;

            try
            {
                // After a logout the old connection can be half-closed: always start from a fresh one
                if (steamClient.IsConnected)
                {
                    AppLog.Info("Closing the old connection before logging in");
                    steamClient.Disconnect();
                    for (int i = 0; i < 30 && steamClient.IsConnected; i++) await Task.Delay(100);
                }

                bool connected = false;

                for (int attempt = 1; !connected && attempt <= 5; attempt++)
                {
                    connectionCompletionSource = new TaskCompletionSource<bool>();
                    steamClient.Connect();
                    connected = await WaitForSteamConnectionAsync(TimeSpan.FromSeconds(10));
                    AppLog.Info("Connection attempt {0}: {1}", attempt, connected ? "OK" : "failed");
                }

                if (!connected)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Failed to connect to Steam. (Maybe Steam maintenance..)");
                    return;
                }

                string accountName = username;
                string token = null;
                lastLoginId = (uint)(new Random().Next(10000, 10000000));

                if (TokenStore.Exists(username))
                {
                    try
                    {
                        token = TokenStore.Load(username);
                    }
                    catch (Exception ex)
                    {
                        // unreadable (for example copied from another PC/user): log in with the password again
                        AppLog.Error(ex, "Saved login could not be read");
                        TokenStore.Delete(username);
                    }
                }

                if (token == null)
                {
                    if (string.IsNullOrEmpty(password))
                    {
                        InfoForm.InfoHelper.CustomMessageBox.Show("Error", "A password is needed to log in.");
                        return;
                    }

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

                awaitingLogon = true;
                steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = accountName,
                    AccessToken = token,
                    ShouldRememberPassword = true,
                    LoginID = lastLoginId,
                });
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Login cancelled by the user");
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Login failed");
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login failed: " + ex.Message);
            }
        }

        // The token replaces the password, so don't keep it on disk.
        private static void ForgetPassword(string username)
        {
            AccountStore.Update(root =>
            {
                var account = root.Accounts.Find(a => a.username == username);
                if (account != null) account.password = "";
            });
        }

        public void Logout()
        {
            AppLog.Info("Logging out");
            wantOnline = false; // from now on a disconnect is expected: don't reconnect

            var cts = reconnectCts;
            if (cts != null) cts.Cancel();

            awaitingLogon = false;
            IsLoggedIn = false;
            loginUser = null;
            CurrentUsername = null;
            CurrentSteamID = 0;
            steamID = null;
            UserPersonaName = null;
            UserCountry = null;
            ownAvatarHash = null;

            try
            {
                steamUser.LogOff();
                steamClient.Disconnect(); // close the connection right now, so the next login starts clean
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "LogOff failed");
            }

            RaiseStateChanged();
        }

        // Called when Windows wakes up: the old connection is usually dead.
        public void OnResume()
        {
            if (wantOnline && IsLoggedIn) steamClient.Disconnect();
        }

        // ---------------- Steam callbacks ----------------

        private void OnConnected(SteamClient.ConnectedCallback callback)
        {
            AppLog.Info("Connected to Steam");
            var source = connectionCompletionSource;
            if (source != null) source.TrySetResult(true);
        }

        private void OnDisconnected(SteamClient.DisconnectedCallback callback)
        {
            // This callback can belong to an OLD connection (for example the one closed by a logout)
            // that is only now being processed while a new connection is already up. The new one wins.
            if (steamClient.IsConnected)
            {
                AppLog.Info("Ignoring the disconnect of an old connection");
                return;
            }

            AppLog.Info("Disconnected from Steam (user initiated: {0}, should be online: {1})", callback.UserInitiated, wantOnline);
            IsLoggedIn = false;
            awaitingLogon = false;

            // Only a real failure to connect ends the wait. Disconnects that we caused ourselves
            // (closing the old connection before a new login) must not make the new attempt fail.
            if (!callback.UserInitiated)
            {
                var source = connectionCompletionSource;
                if (source != null) source.TrySetResult(false);
            }

            if (wantOnline && !reconnecting)
            {
                reconnecting = true;
                reconnectCts = new CancellationTokenSource();
                var token = reconnectCts.Token;
                Task.Run(() => ReconnectLoop(token));
            }
            RaiseStateChanged();
        }

        private void OnLoggedOn(SteamUser.LoggedOnCallback callback)
        {
            lastLogonResult = callback.Result;
            awaitingLogon = false;

            if (callback.Result == EResult.OK)
            {
                AppLog.Info("Successfully logged on");
                steamID = steamUser.SteamID.ConvertToUInt64().ToString();
                CurrentSteamID = steamUser.SteamID.ConvertToUInt64();
                UserCountry = callback.IPCountryCode;

                IsLoggedIn = true;
                wantOnline = true;

                string user = loginUser;
                AccountStore.Update(root =>
                {
                    var account = root.Accounts.Find(a => a.username == user);
                    if (account == null) return;

                    if (account.LoginState >= 0 && account.LoginState < Extensions.statesList.Count)
                    {
                        steamFriends.SetPersonaState(Extensions.statesList[account.LoginState]);
                    }
                    account.LastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                });
            }
            else
            {
                AppLog.Warn("Unable to logon to Steam: " + callback.Result + " / " + callback.ExtendedResult);

                var source = connectionCompletionSource;
                if (source != null) source.TrySetResult(false);

                bool tokenIsBad = callback.Result == EResult.Expired || callback.Result == EResult.Revoked
                                  || callback.Result == EResult.AccessDenied || callback.Result == EResult.InvalidPassword;

                if (tokenIsBad && loginUser != null)
                {
                    wantOnline = false; // retrying with a bad token would fail forever
                    TokenStore.Delete(loginUser);
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login session expired. Log in again with your password.");
                }
                else if (!reconnecting)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", callback.Result + " / " + callback.ExtendedResult);
                }
            }

            RaiseStateChanged();
        }

        private void OnLoggedOff(SteamUser.LoggedOffCallback callback)
        {
            AppLog.Info("Logged off from Steam: " + callback.Result);
            bool busy = awaitingLogon || loginRunning == 1;
            awaitingLogon = false;
            if (callback.Result == EResult.LoggedInElsewhere || callback.Result == EResult.LogonSessionReplaced)
            {
                wantOnline = false; // another client took over; don't fight it
            }

            var source = connectionCompletionSource;
            if (source != null) source.TrySetResult(false);

            if (!wantOnline && !IsLoggedIn && !busy)
            {
                steamClient.Disconnect(); // clean end of a logout
            }
            RaiseStateChanged();
        }

        // Steam sends our own persona (name and avatar) a moment after the logon
        private void OnPersonaState(SteamFriends.PersonaStateCallback callback)
        {
            if (!IsLoggedIn || callback.FriendID.ConvertToUInt64() != CurrentSteamID) return;

            ownAvatarHash = callback.AvatarHash;
            if (!string.IsNullOrEmpty(callback.Name)) UserPersonaName = callback.Name;
            RaiseStateChanged();
        }

        private void OnAccountInfo(SteamUser.AccountInfoCallback callback)
        {
            UserPersonaName = callback.PersonaName;
            UserCountry = callback.Country;
            RaiseStateChanged();
        }

        // ---------------- Reconnecting ----------------

        private async Task ReconnectLoop(CancellationToken token)
        {
            RaiseStateChanged();
            int delaySeconds = 5;
            try
            {
                while (wantOnline && !token.IsCancellationRequested)
                {
                    if (lastLogonResult == EResult.RateLimitExceeded || lastLogonResult == EResult.AccountLoginDeniedThrottle)
                    {
                        delaySeconds = 1800; // Steam is throttling us: wait 30 minutes
                    }

                    AppLog.Info("Reconnecting in {0}s...", delaySeconds);
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token);
                    delaySeconds = Math.Min(delaySeconds * 2, 60);

                    if (!wantOnline || IsLoggedIn) break;

                    try
                    {
                        if (!steamClient.IsConnected)
                        {
                            connectionCompletionSource = new TaskCompletionSource<bool>();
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
                            await Task.Delay(500, token);
                        }

                        if (IsLoggedIn) break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error(ex, "Reconnect attempt failed");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Reconnecting stopped");
            }
            finally
            {
                reconnecting = false;
                RaiseStateChanged();
            }
        }

        private async Task<bool> WaitForSteamConnectionAsync(TimeSpan timeout)
        {
            var source = connectionCompletionSource;
            var completed = await Task.WhenAny(source.Task, Task.Delay(timeout));
            return completed == source.Task && source.Task.Result;
        }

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
                    AppLog.Error(ex, "Steam callback failed");
                }
            }
        }

        // ---------------- Group chats (not saved yet) ----------------

        private void OnServiceMethod(SteamUnifiedMessages.ServiceMethodNotification notification)
        {
            if (notification == null) return;

            if (notification.MethodName == "ChatRoomClient.NotifyIncomingChatMessage#1")
            {
                OnIncomingChatMessage((CChatRoom_IncomingChatMessage_Notification)notification.Body);
            }
        }

        private void OnIncomingChatMessage(CChatRoom_IncomingChatMessage_Notification notification)
        {
            // TODO: save these messages like ChatRecorder does for friends.
            // Use notification.message_no_bbcode when it's there, otherwise notification.message
            // (with "\[" and "\\" un-escaped). The group is notification.chat_group_id / chat_id.
        }

        // ---------------- Helpers for the UI ----------------

        private static bool HasData(byte[] hash)
        {
            return hash != null && hash.Any(b => b != 0);
        }

        public static string GetAvatarLink(ulong steamid)
        {
            try
            {
                byte[] hash = (steamid == CurrentSteamID && HasData(ownAvatarHash))
                    ? ownAvatarHash
                    : (steamFriends != null ? steamFriends.GetFriendAvatar(steamid) : null);
                if (HasData(hash))
                {
                    return AvatarBase + BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant() + AvatarSuffix;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "GetAvatarLink");
            }
            return Extensions.ResolveAvatar(steamid.ToString());
        }
    }

#if DEBUG
    // SteamKit's own debug output (every packet) goes to the log in Debug builds only
    class SteamKitLogListener : IDebugListener
    {
        public void WriteLine(string category, string msg)
        {
            AppLog.Info("SteamKit {0}: {1}", category, msg);
        }
    }
#endif
}