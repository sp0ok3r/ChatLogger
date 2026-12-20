using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChatLogger.Helpers;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

/*
 * todo
 *  - save group chat messages (see OnIncomingChatMessage)
 */

namespace ChatLogger
{
    // Everything about the connection to Steam: log in, stay online, reconnect, log out.
    // Saving the chat messages is done by ChatRecorder; the window listens to the events.
    //
    public class HandleLogin
    {
        private const string AvatarBase = "https://avatars.akamai.steamstatic.com/";
        private const string AvatarSuffix = "_full.jpg";

        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LogonTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ThrottleCooldown = TimeSpan.FromMinutes(30);

        // Steam seems to cut a new connection that logs on right after the previous one closed.
        private static readonly TimeSpan MinLoginSpacing = TimeSpan.FromSeconds(10);

        private static readonly uint LoginId = ComputeLoginId();

        // Shared by all connections: keeps the server list (and which servers failed) between connections.
        private static readonly SteamConfiguration SteamConfig =
            SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket));

        // ---- What the window reads ----
        public static string UserPersonaName, UserCountry, CurrentUsername, steamID;
        public static ulong CurrentSteamID;
        public static bool IsLoggedIn { get; private set; }
        public static bool IsReconnecting => reconnecting && wantOnline;

        // True while the first login is running (the window keeps the login button disabled)
        public static bool IsConnecting => initialLoginRunning;
        public static bool HasOwnAvatar => HasData(ownAvatarHash);
        public static SteamFriends steamFriends { get { var s = current; return s != null ? s.Friends : null; } }

        // Both can be raised from a background thread: use BeginInvoke in the handler.
        public event EventHandler StateChanged;
        public event Action<string, bool> MessageLogged; // text, sent by me

        // ---- Shared state ----
        private static volatile Session current;           // the connection in use (or null)
        private static volatile bool wantOnline;           // true after the first successful login until logout
        private static volatile bool reconnecting;         // a connection was lost and we are getting back online
        private static volatile bool initialLoginRunning;
        private static byte[] ownAvatarHash;
        private static string loginUser;                   // account being used (key of the saved login)
        private static string lastAccountName;
        private static volatile EResult lastLogonResult;   // how the last connection ended or why a logon failed
        private static DateTime lastSessionReplacedUtc = DateTime.MinValue;
        private static DateTime lastConnectionEndUtc = DateTime.MinValue; // when a connection that was up was closed
        private static volatile bool stopBecauseReplaced;

        private readonly object gate = new object();
        private CancellationTokenSource supervisorCts;
        private Task supervisorTask;

        // One connection to Steam
        private sealed class Session
        {
            public SteamClient Client;
            public CallbackManager Manager;
            public SteamUser User;
            public SteamFriends Friends;
            public ChatRecorder Recorder;

            public readonly CancellationTokenSource PumpCts = new CancellationTokenSource();
            public readonly TaskCompletionSource<bool> ClosedTcs = NewTcs<bool>();
            public volatile TaskCompletionSource<bool> ConnectTcs;
            public volatile TaskCompletionSource<EResult> LogonTcs;
            public volatile bool Ended;
            public volatile bool WasConnected;
        }

        private static TaskCompletionSource<T> NewTcs<T>()
        {
            return new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        static HandleLogin()
        {
#if DEBUG
            DebugLog.AddListener(new SteamKitLogListener());
            DebugLog.Enabled = true;
#endif
        }

        private static uint ComputeLoginId()
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in "ChatLogger|" + Environment.MachineName) hash = (hash ^ c) * 16777619;
                return (hash % 0x00FFFFFF) + 1; // never 0
            }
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

        // ================= Public: log in / out =================

        // password can be null when a saved login (token) exists.
        // Returns when the first login attempt is over (the connection then stays up by itself).
        public async Task StartLogin(string username, string password)
        {
            Task previous;
            lock (gate)
            {
                if (IsLoggedIn || reconnecting) return;
                if (supervisorTask != null && !supervisorTask.IsCompleted
                    && supervisorCts != null && !supervisorCts.IsCancellationRequested) return; // already running
                previous = supervisorTask;
            }

            // a logout that is still closing its connection finishes first (a few milliseconds)
            if (previous != null) await previous;

            TaskCompletionSource<bool> first;
            lock (gate)
            {
                if (supervisorTask != null && !supervisorTask.IsCompleted) return;

                supervisorCts = new CancellationTokenSource();
                var ct = supervisorCts.Token;
                first = NewTcs<bool>();
                initialLoginRunning = true;
                supervisorTask = Task.Run(() => SuperviseAsync(username, password, ct, first));
            }
            RaiseStateChanged();

            await first.Task;
        }

        public static bool RequestFriendMessageHistory(ulong steamId)
        {
            Session s = current;
            if (!IsLoggedIn || s == null || s.Ended || s.Friends == null)
                return false;

            try
            {
                s.Friends.RequestMessageHistory(new SteamID(steamId));
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Could not request friend message history");
                return false;
            }
        }

        public void Logout()
        {
            AppLog.Info("Logging out");

            CancellationTokenSource cts;
            lock (gate) { cts = supervisorCts; }
            try
            {
                if (cts != null) cts.Cancel(); // the supervisor closes the connection
            }
            catch (ObjectDisposedException)
            {
                // already finished
            }

            wantOnline = false;
            reconnecting = false;
            ResetIdentity();
            RaiseStateChanged();
        }

        // Used when the program closes or after a logout: waits until the connection is really closed
        public async Task StopAfterLogoutAsync()
        {
            Logout();

            Task task;
            lock (gate) { task = supervisorTask; }
            if (task != null) await Task.WhenAny(task, Task.Delay(5000));
        }

        // Called when Windows wakes up: the old connection is usually dead.
        public void OnResume()
        {
            var s = current;
            if (!wantOnline || !IsLoggedIn || s == null) return;

            AppLog.Info("Back from sleep: reconnecting");
            try
            {
                s.Client.Disconnect(); // the supervisor sees the connection is gone and reconnects
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Disconnect after sleep failed");
            }
        }

        private static void ResetIdentity()
        {
            IsLoggedIn = false;
            loginUser = null;
            CurrentUsername = null;
            CurrentSteamID = 0;
            steamID = null;
            UserPersonaName = null;
            UserCountry = null;
            ownAvatarHash = null;
        }

        // ================= The supervisor =================

        private async Task SuperviseAsync(string username, string password, CancellationToken ct, TaskCompletionSource<bool> first)
        {
            Session s = null;
            try
            {
                s = await FirstLoginAsync(username, password, ct);
                if (s == null) return; // the reason was shown to the user

                wantOnline = true;
                initialLoginRunning = false;
                first.TrySetResult(true);

                while (true)
                {
                    // stay here as long as the connection lives
                    await WaitUntilClosedAsync(s, ct);

                    AppLog.Info("Lost the connection to Steam");
                    IsLoggedIn = false;
                    reconnecting = true;
                    RaiseStateChanged();

                    EndSession(s);
                    s = await ReconnectAsync(ct);
                    if (s == null) return; // we gave up (the reason was shown)

                    reconnecting = false;
                    RaiseStateChanged();
                }
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Login/reconnect stopped");
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Connection supervisor failed");
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login failed: " + ex.Message);
            }
            finally
            {
                EndSession(s);

                bool endedByItself = wantOnline && !ct.IsCancellationRequested;
                wantOnline = false;
                reconnecting = false;
                initialLoginRunning = false;
                if (endedByItself || IsLoggedIn) ResetIdentity();

                first.TrySetResult(false);
                RaiseStateChanged();
            }
        }

        private static async Task WaitUntilClosedAsync(Session s, CancellationToken ct)
        {
            await Task.WhenAny(s.ClosedTcs.Task, Task.Delay(Timeout.Infinite, ct));
            ct.ThrowIfCancellationRequested();
        }

        // The first login: saved login (token) or password (+ Steam Guard). Returns the connection, or null.
        private async Task<Session> FirstLoginAsync(string username, string password, CancellationToken ct)
        {
            loginUser = username;
            CurrentUsername = username;
            ownAvatarHash = null;
            lastAccountName = null;
            lastLogonResult = EResult.OK;
            stopBecauseReplaced = false;

            string token = null;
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

            if (token == null && string.IsNullOrEmpty(password))
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "A password is needed to log in.");
                return null;
            }

            var s = await ConnectNewSessionAsync(4, ct);
            if (s == null)
            {
                InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Failed to connect to Steam. (Maybe Steam maintenance..)");
                return null;
            }

            bool success = false;
            try
            {
                string accountName = username;

                if (token == null)
                {
                    var authSession = await s.Client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
                    {
                        Username = username,
                        Password = password,
                        Authenticator = new DeviceAuth(),
                        IsPersistentSession = true,
                    });

                    var poll = await authSession.PollingWaitForResultAsync(ct);
                    ct.ThrowIfCancellationRequested();

                    accountName = poll.AccountName;
                    token = poll.RefreshToken;
                    TokenStore.Save(username, token);
                }

                lastAccountName = accountName;
                ForgetPassword(username);

                EResult result = await LogOnAsync(s, accountName, token, ct);
                if (result == EResult.OK)
                {
                    success = true;
                    return s;
                }

                lastLogonResult = result;
                AppLog.Warn("Unable to logon to Steam: " + result);

                if (IsTokenRejected(result))
                {
                    TokenStore.Delete(username);
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login session expired. Log in again with your password.");
                }
                else
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Steam said: " + result);
                }
                return null;
            }
            finally
            {
                if (!success) EndSession(s);
            }
        }

        // After a lost connection: wait (the time depends on how it ended), connect, log on. Repeat until it works.
        // Returns null when it makes no sense to continue.
        private async Task<Session> ReconnectAsync(CancellationToken ct)
        {
            int failures = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                EResult last = lastLogonResult;

                if (stopBecauseReplaced)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Another session with this account replaced ChatLogger twice in an hour. Stopped, to avoid a fight.");
                    return null;
                }
                if (last == EResult.AccountDisabled)
                {
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "This Steam account is disabled.");
                    return null;
                }
                if (IsTokenRejected(last))
                {
                    if (loginUser != null) TokenStore.Delete(loginUser);
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Login session expired. Log in again with your password.");
                    return null;
                }

                TimeSpan delay = (last == EResult.RateLimitExceeded || last == EResult.AccountLoginDeniedThrottle)
                    ? ThrottleCooldown                                              // Steam is throttling us
                    : TimeSpan.FromSeconds(Math.Min(2 << Math.Min(failures, 5), 60)); // 2, 4, 8, 16, 32, 60 seconds

                AppLog.Info("Reconnecting in {0}s...", (int)delay.TotalSeconds);
                await Task.Delay(delay, ct);

                string token;
                try
                {
                    token = TokenStore.Load(loginUser);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "Reconnect: the saved login could not be read");
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "The saved login could not be read. Log in again with your password.");
                    return null;
                }

                var s = await ConnectNewSessionAsync(1, ct);
                if (s == null)
                {
                    failures++;
                    continue;
                }

                EResult result;
                try
                {
                    result = await LogOnAsync(s, lastAccountName, token, ct);
                }
                catch (Exception)
                {
                    EndSession(s);
                    throw;
                }

                if (result == EResult.OK)
                {
                    AppLog.Info("Reconnected");
                    return s;
                }

                lastLogonResult = result;
                AppLog.Warn("Reconnect: logon refused: " + result);
                EndSession(s);
                failures++;
            }
        }

        // ================= Connections =================

        private Session NewSession()
        {
            var s = new Session();
            s.Client = new SteamClient(SteamConfig);
            s.Manager = new CallbackManager(s.Client);
            s.User = s.Client.GetHandler<SteamUser>();
            s.Friends = s.Client.GetHandler<SteamFriends>();

            s.Recorder = new ChatRecorder(s.Friends, () => s.User.SteamID != null ? s.User.SteamID.ConvertToUInt64() : CurrentSteamID);
            s.Recorder.MessageLogged += (text, sent) =>
            {
                var handler = MessageLogged;
                if (handler != null) handler(text, sent);
            };

            s.Manager.Subscribe<SteamClient.ConnectedCallback>(cb => OnConnected(s));
            s.Manager.Subscribe<SteamClient.DisconnectedCallback>(cb => OnDisconnected(s, cb));
            s.Manager.Subscribe<SteamUser.LoggedOnCallback>(cb => OnLoggedOn(s, cb));
            s.Manager.Subscribe<SteamUser.LoggedOffCallback>(cb => OnLoggedOff(s, cb));
            s.Manager.Subscribe<SteamUser.AccountInfoCallback>(cb => OnAccountInfo(s, cb));
            s.Manager.Subscribe<SteamFriends.PersonaStateCallback>(cb => OnPersonaState(s, cb));
            s.Manager.Subscribe<SteamFriends.FriendMsgCallback>(s.Recorder.OnFriendMsg);
            s.Manager.Subscribe<SteamFriends.FriendMsgEchoCallback>(s.Recorder.OnFriendEchoMsg);
            s.Manager.Subscribe<SteamFriends.ChatMsgCallback>(s.Recorder.OnChatRoomMsg);
            s.Manager.Subscribe<SteamUnifiedMessages.ServiceMethodNotification>(OnServiceMethod);
            s.Manager.Subscribe<SteamFriends.FriendMsgHistoryCallback>(s.Recorder.OnFriendMsgHistory);

            current = s;
            Task.Factory.StartNew(() => Pump(s), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return s;
        }

        private static void Pump(Session s)
        {
            while (!s.PumpCts.IsCancellationRequested)
            {
                try
                {
                    s.Manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                }
                catch (Exception ex)
                {
                    AppLog.Error(ex, "Steam callback failed");
                }
            }
        }

        // Connects with a brand-new client. Returns null when it did not work.
        private async Task<Session> ConnectNewSessionAsync(int attempts, CancellationToken ct)
        {
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await WaitForLoginSpacingAsync(ct);

                var s = NewSession();
                try
                {
                    var connected = NewTcs<bool>();
                    s.ConnectTcs = connected;
                    s.Client.Connect();

                    var done = await Task.WhenAny(connected.Task, Task.Delay(ConnectTimeout, ct));
                    ct.ThrowIfCancellationRequested();

                    bool ok = done == connected.Task && connected.Task.Result;
                    AppLog.Info("Connection attempt {0}: {1}", attempt, ok ? "OK" : "failed");
                    if (ok) return s;
                }
                catch (Exception)
                {
                    EndSession(s);
                    throw;
                }

                EndSession(s);
                if (attempt < attempts) await Task.Delay(1000, ct);
            }
            return null;
        }

        // A new connection starts at least MinLoginSpacing after the last one was closed
        private static async Task WaitForLoginSpacingAsync(CancellationToken ct)
        {
            if (lastConnectionEndUtc == DateTime.MinValue) return; // first connection since the program started

            TimeSpan since = DateTime.UtcNow - lastConnectionEndUtc;
            TimeSpan wait = MinLoginSpacing - since;
            AppLog.Info("The last connection ended {0:0.0}s ago", since.TotalSeconds);

            if (wait > TimeSpan.Zero)
            {
                AppLog.Info("Waiting {0:0.0}s before connecting again, so Steam does not cut the new connection", wait.TotalSeconds);
                await Task.Delay(wait, ct);
            }
        }

        private static async Task<EResult> LogOnAsync(Session s, string accountName, string token, CancellationToken ct)
        {
            var logon = NewTcs<EResult>();
            s.LogonTcs = logon;

            s.User.LogOn(new SteamUser.LogOnDetails
            {
                Username = accountName,
                AccessToken = token,
                ShouldRememberPassword = true,
                LoginID = LoginId,
            });

            var done = await Task.WhenAny(logon.Task, Task.Delay(LogonTimeout, ct));
            ct.ThrowIfCancellationRequested();

            if (done != logon.Task)
            {
                AppLog.Warn("Steam did not answer the logon in time");
                return EResult.Timeout;
            }
            return logon.Task.Result;
        }

        // Steam sets the account offline as soon as the connection is closed.
        private static void EndSession(Session s)
        {
            if (s == null || s.Ended) return;
            s.Ended = true;
            if (s.WasConnected) lastConnectionEndUtc = DateTime.UtcNow;

            try
            {
                if (s.Client.IsConnected) s.Client.Disconnect();
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Closing the connection failed");
            }

            s.PumpCts.Cancel();
            if (ReferenceEquals(current, s)) current = null;
        }

        private static bool IsTokenRejected(EResult result)
        {
            return result == EResult.Expired || result == EResult.Revoked
                || result == EResult.AccessDenied || result == EResult.InvalidPassword;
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

        // ================= Steam callbacks (they only record facts; the supervisor decides) =================

        private void OnConnected(Session s)
        {
            AppLog.Info("Connected to Steam");
            s.WasConnected = true;
            var connect = s.ConnectTcs;
            if (connect != null) connect.TrySetResult(true);
        }

        private void OnDisconnected(Session s, SteamClient.DisconnectedCallback callback)
        {
            AppLog.Info("Disconnected from Steam (user initiated: {0})", callback.UserInitiated);

            s.ClosedTcs.TrySetResult(true);

            var connect = s.ConnectTcs;
            if (connect != null) connect.TrySetResult(false); // no effect when it already connected

            var logon = s.LogonTcs;
            if (logon != null) logon.TrySetResult(EResult.NoConnection);
        }

        private void OnLoggedOn(Session s, SteamUser.LoggedOnCallback callback)
        {
            if (s.Ended || !ReferenceEquals(s, current))
            {
                AppLog.Info("Ignoring a logon result of an old connection");
                return;
            }

            var logon = s.LogonTcs;

            if (callback.Result == EResult.OK)
            {
                AppLog.Info("Successfully logged on");
                lastLogonResult = EResult.OK;

                CurrentSteamID = s.User.SteamID.ConvertToUInt64();
                steamID = CurrentSteamID.ToString();
                UserCountry = callback.IPCountryCode;
                IsLoggedIn = true;

                string user = loginUser;
                EPersonaState? wantedState = null;
                AccountStore.Update(root =>
                {
                    var account = root.Accounts.Find(a => a.username == user);
                    if (account == null) return;

                    if (account.LoginState >= 0 && account.LoginState < Extensions.statesList.Count)
                    {
                        wantedState = Extensions.statesList[account.LoginState];
                    }
                    account.LastLoginTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                });

                if (wantedState.HasValue)
                {
                    // SteamKit sends its first heartbeat at this very moment, and its WebSocket connection
                    // drops when two messages are sent at the same time. So send ours a moment later.
                    EPersonaState state = wantedState.Value;
                    Task.Delay(1500).ContinueWith(_ =>
                    {
                        if (!s.Ended && ReferenceEquals(s, current) && s.Client.IsConnected) s.Friends.SetPersonaState(state);
                    });
                }
            }
            else
            {
                AppLog.Warn("Logon refused: " + callback.Result + " / " + callback.ExtendedResult);
            }

            if (logon != null) logon.TrySetResult(callback.Result);
            RaiseStateChanged();
        }

        private void OnLoggedOff(Session s, SteamUser.LoggedOffCallback callback)
        {
            AppLog.Info("Logged off from Steam: " + callback.Result);
            if (s.Ended || !ReferenceEquals(s, current)) return;

            // The supervisor uses this to decide how long to wait before reconnecting
            lastLogonResult = callback.Result > EResult.OK ? callback.Result : EResult.Invalid;

            if (callback.Result == EResult.LogonSessionReplaced)
            {
                var now = DateTime.UtcNow;
                if ((now - lastSessionReplacedUtc).TotalHours < 1) stopBecauseReplaced = true; // two in an hour: another client is fighting us
                lastSessionReplacedUtc = now;
            }

            IsLoggedIn = false;
            RaiseStateChanged();

            try
            {
                s.Client.Disconnect(); // ends this connection; the supervisor then reconnects
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Disconnect after log off failed");
            }
        }

        // Steam sends our own persona (name and avatar) a moment after the logon
        private void OnPersonaState(Session s, SteamFriends.PersonaStateCallback callback)
        {
            if (!ReferenceEquals(s, current) || !IsLoggedIn || callback.FriendID.ConvertToUInt64() != CurrentSteamID) return;

            ownAvatarHash = callback.AvatarHash;
            if (!string.IsNullOrEmpty(callback.Name)) UserPersonaName = callback.Name;
            RaiseStateChanged();
        }

        private void OnAccountInfo(Session s, SteamUser.AccountInfoCallback callback)
        {
            if (!ReferenceEquals(s, current) || !IsLoggedIn) return;

            UserPersonaName = callback.PersonaName;
            UserCountry = callback.Country;
            RaiseStateChanged();
        }

        // ================= Group chats (not saved yet) =================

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

        // ================= Helpers for the window =================

        private static bool HasData(byte[] hash)
        {
            return hash != null && hash.Any(b => b != 0);
        }

        public static string GetAvatarLink(ulong steamid)
        {
            try
            {
                var friends = steamFriends;
                byte[] hash = (steamid == CurrentSteamID && HasData(ownAvatarHash))
                    ? ownAvatarHash
                    : (friends != null ? friends.GetFriendAvatar(steamid) : null);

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