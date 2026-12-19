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
        public static bool HasOwnAvatar => HasData(ownAvatarHash);
        public static SteamFriends steamFriends { get; private set; }

        // The UI can react to these instead of polling.
        // Both can be raised from a background thread: use BeginInvoke in the handler.
        public event EventHandler StateChanged;
        public event Action<string, bool> MessageLogged;

        private static string loginUser;
        private static volatile bool reconnecting;
        private static int loginRunning;
        private static byte[] ownAvatarHash;
        private CancellationTokenSource loginCts;
        private CancellationTokenSource reconnectCts;
        private readonly CancellationTokenSource callbackManagerCts = new CancellationTokenSource();
        private static volatile bool awaitingLogon;
        private readonly object reconnectLock = new object();

        private readonly SteamClient steamClient;
        private readonly CallbackManager manager;
        private readonly Task callbackManagerTask;
        private readonly SteamUser steamUser;
        private readonly SteamUnifiedMessages steamUnified;
        private readonly ChatRecorder recorder;

        private TaskCompletionSource<bool> connectionCompletionSource;
        private TaskCompletionSource<bool> loginTaskCompletionSource;
        private TaskCompletionSource<bool> logonCompletionSource;
        private TaskCompletionSource<bool> disconnectCompletionSource;
        private TaskCompletionSource<bool> logoutCompletionSource;
        private TaskCompletionSource<bool> loggedOffCompletionSource;
        private int intentionalDisconnectPending;
        private static volatile bool wantOnline;
        private volatile EResult lastLogonResult;
        private string lastAccountName;
        private uint lastLoginId;

        private static TaskCompletionSource<bool> NewCompletionSource()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private void StopReconnect()
        {
            CancellationTokenSource cts;
            lock (reconnectLock)
            {
                cts = reconnectCts;
                reconnectCts = null;
                reconnecting = false;
            }

            if (cts == null) return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The reconnect loop completed and disposed its source concurrently.
            }
        }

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

            callbackManagerTask = Task.Factory.StartNew(
                () => RunCallbackManager(callbackManagerCts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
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

            var cts = new CancellationTokenSource();
            var completion = NewCompletionSource();
            loginCts = cts;
            loginTaskCompletionSource = completion;
            try
            {
                await StartLoginCore(username, password, cts.Token);
            }
            finally
            {
                if (ReferenceEquals(loginCts, cts)) loginCts = null;
                cts.Dispose();
                Interlocked.Exchange(ref loginRunning, 0);
                completion.TrySetResult(true);
                if (ReferenceEquals(loginTaskCompletionSource, completion))
                {
                    loginTaskCompletionSource = null;
                }
                StartReconnectIfNeeded();
                RaiseStateChanged(); // lets the window enable the login button again
            }
        }

        private async Task StartLoginCore(string username, string password, CancellationToken cancellationToken)
        {
            if (IsLoggedIn) return;

            loginUser = username;
            CurrentUsername = username;
            ownAvatarHash = null;
            lastLogonResult = default(EResult);

            try
            {
                var logout = logoutCompletionSource;
                if (logout != null)
                {
                    await logout.Task;
                    if (ReferenceEquals(logoutCompletionSource, logout))
                    {
                        logoutCompletionSource = null;
                    }
                }

                bool connected = steamClient.IsConnected;

                for (int attempt = 1; !connected && attempt <= 5; attempt++)
                {
                    var connection = NewCompletionSource();
                    connectionCompletionSource = connection;
                    steamClient.Connect();
                    connected = await WaitForSteamConnectionAsync(connection, TimeSpan.FromSeconds(10), cancellationToken);
                    AppLog.Info("Connection attempt {0}: {1}", attempt, connected ? "OK" : "failed");
                    if (!connected && !connection.Task.IsCompleted)
                    {
                        AppLog.Warn("Timed out waiting for Steam connection");
                        await DisconnectClient();
                        break;
                    }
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
                    cancellationToken.ThrowIfCancellationRequested();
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

                    var pollResponse = await authSession.PollingWaitForResultAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    accountName = pollResponse.AccountName;
                    token = pollResponse.RefreshToken;
                    TokenStore.Save(username, token);
                }

                cancellationToken.ThrowIfCancellationRequested();
                lastAccountName = accountName;
                ForgetPassword(username);

                awaitingLogon = true;
                var logon = NewCompletionSource();
                logonCompletionSource = logon;
                steamUser.LogOn(new SteamUser.LogOnDetails
                {
                    Username = accountName,
                    AccessToken = token,
                    ShouldRememberPassword = true,
                    LoginID = lastLoginId,
                });

                bool loggedOn = await WaitForLogonAsync(logon, TimeSpan.FromSeconds(30), cancellationToken);
                if (!loggedOn && !logon.Task.IsCompleted)
                {
                    if (ReferenceEquals(logonCompletionSource, logon))
                    {
                        logonCompletionSource = null;
                        awaitingLogon = false;
                    }

                    AppLog.Warn("Timed out waiting for Steam to finish logging on");
                    await DisconnectClient();
                    InfoForm.InfoHelper.CustomMessageBox.Show("Error", "Timed out waiting for Steam to log in.");
                }
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Login cancelled by the user");
            }
            catch (Exception ex)
            {
                var logon = logonCompletionSource;
                logonCompletionSource = null;
                awaitingLogon = false;
                if (logon != null) logon.TrySetResult(false);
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

        private Task DisconnectClient()
        {
            var pendingDisconnect = disconnectCompletionSource;
            if (pendingDisconnect != null && !pendingDisconnect.Task.IsCompleted)
            {
                return pendingDisconnect.Task;
            }

            var source = NewCompletionSource();
            disconnectCompletionSource = source;

            try
            {
                if (steamClient.IsConnected)
                {
                    Interlocked.Exchange(ref intentionalDisconnectPending, 1);
                    steamClient.Disconnect();
                }
                else
                {
                    source.TrySetResult(true);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref intentionalDisconnectPending, 0);
                source.TrySetResult(true);
                AppLog.Error(ex, "Disconnect failed");
            }

            return source.Task;
        }

        public void Logout()
        {
            AppLog.Info("Logging out");
            bool wasLoggedIn = IsLoggedIn;
            wantOnline = false; // from now on a disconnect is expected: don't reconnect

            StopReconnect();

            awaitingLogon = false;
            var logon = logonCompletionSource;
            logonCompletionSource = null;
            if (logon != null) logon.TrySetResult(false);
            IsLoggedIn = false;
            loginUser = null;
            CurrentUsername = null;
            CurrentSteamID = 0;
            steamID = null;
            UserPersonaName = null;
            UserCountry = null;
            ownAvatarHash = null;
            lastAccountName = null;
            lastLoginId = 0;
            lastLogonResult = default(EResult);

            var login = loginCts;
            if (login != null)
            {
                try
                {
                    login.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The login operation completed concurrently.
                }
            }

            var logout = NewCompletionSource();
            logoutCompletionSource = logout;
            var loggedOff = NewCompletionSource();
            loggedOffCompletionSource = loggedOff;

            try
            {
                if (wasLoggedIn && steamClient.IsConnected)
                {
                    steamUser.LogOff();
                    _ = CompleteLogoutAsync(logout, loggedOff);
                }
                else
                {
                    _ = DisconnectAndCompleteLogoutAsync(logout);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Steam logoff request failed");
                _ = DisconnectAndCompleteLogoutAsync(logout);
            }

            RaiseStateChanged();
        }

        public async Task StopAfterLogoutAsync()
        {
            Logout();

            var login = loginTaskCompletionSource;
            var logout = logoutCompletionSource;
            var pendingTasks = new Task[2];
            pendingTasks[0] = login != null ? login.Task : Task.CompletedTask;
            pendingTasks[1] = logout != null ? logout.Task : Task.CompletedTask;
            await Task.WhenAll(pendingTasks);

            callbackManagerCts.Cancel();
            await callbackManagerTask;
            callbackManagerCts.Dispose();
        }

        private async Task CompleteLogoutAsync(
            TaskCompletionSource<bool> logout,
            TaskCompletionSource<bool> loggedOff)
        {
            try
            {
                var completed = await Task.WhenAny(loggedOff.Task, Task.Delay(TimeSpan.FromSeconds(2)));
                if (completed != loggedOff.Task)
                {
                    AppLog.Warn("Timed out waiting for Steam logoff confirmation; closing the connection");
                }

                await DisconnectClient();
            }
            finally
            {
                loggedOffCompletionSource = null;
                logout.TrySetResult(true);
                if (ReferenceEquals(logoutCompletionSource, logout))
                {
                    logoutCompletionSource = null;
                }
            }
        }

        private async Task DisconnectAndCompleteLogoutAsync(TaskCompletionSource<bool> logout)
        {
            try
            {
                await DisconnectClient();
            }
            finally
            {
                loggedOffCompletionSource = null;
                logout.TrySetResult(true);
                if (ReferenceEquals(logoutCompletionSource, logout))
                {
                    logoutCompletionSource = null;
                }
            }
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
            // A delayed callback from an old socket must not complete the current disconnect
            // or change the state of a newer session.
            if (steamClient.IsConnected)
            {
                AppLog.Info("Ignoring the disconnect of an old connection");
                return;
            }

            bool intentional = Interlocked.Exchange(ref intentionalDisconnectPending, 0) == 1;
            var disconnect = disconnectCompletionSource;
            if (disconnect != null)
            {
                disconnect.TrySetResult(true);
                if (ReferenceEquals(disconnectCompletionSource, disconnect))
                {
                    disconnectCompletionSource = null;
                }
            }

            if (intentional)
            {
                AppLog.Info("Ignoring reconnect after an intentional disconnect");
                RaiseStateChanged();
                return;
            }

            AppLog.Info("Disconnected from Steam (user initiated: {0}, should be online: {1})", callback.UserInitiated, wantOnline);
            IsLoggedIn = false;
            awaitingLogon = false;

            var connection = connectionCompletionSource;
            if (connection != null) connection.TrySetResult(false);

            var logon = logonCompletionSource;
            if (logon != null) logon.TrySetResult(false);

            StartReconnectIfNeeded();
            RaiseStateChanged();
        }

        private void StartReconnectIfNeeded()
        {
            CancellationTokenSource reconnectSource;
            lock (reconnectLock)
            {
                if (!wantOnline || IsLoggedIn || steamClient.IsConnected
                    || Volatile.Read(ref loginRunning) != 0 || reconnectCts != null)
                {
                    return;
                }

                reconnectSource = new CancellationTokenSource();
                reconnectCts = reconnectSource;
                reconnecting = true;
            }

            Task.Run(() => ReconnectLoop(reconnectSource));
        }

        private void OnLoggedOn(SteamUser.LoggedOnCallback callback)
        {
            var logon = logonCompletionSource;
            if (!awaitingLogon || logon == null)
            {
                AppLog.Info("Ignoring a stale logon callback");
                return;
            }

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

            logon.TrySetResult(callback.Result == EResult.OK);
            if (ReferenceEquals(logonCompletionSource, logon))
            {
                logonCompletionSource = null;
            }

            RaiseStateChanged();
        }

        private void OnLoggedOff(SteamUser.LoggedOffCallback callback)
        {
            AppLog.Info("Logged off from Steam: " + callback.Result);
            var loggedOff = loggedOffCompletionSource;
            if (loggedOff != null) loggedOff.TrySetResult(true);

            awaitingLogon = false;
            var logon = logonCompletionSource;
            if (logon != null)
            {
                logon.TrySetResult(false);
                if (ReferenceEquals(logonCompletionSource, logon))
                {
                    logonCompletionSource = null;
                }
            }

            if (callback.Result == EResult.LoggedInElsewhere || callback.Result == EResult.LogonSessionReplaced)
            {
                wantOnline = false; // another client took over; don't fight it
                StopReconnect();
            }

            IsLoggedIn = false;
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
            if (!IsLoggedIn) return;

            UserPersonaName = callback.PersonaName;
            UserCountry = callback.Country;
            RaiseStateChanged();
        }

        // ---------------- Reconnecting ----------------

        private async Task ReconnectLoop(CancellationTokenSource reconnectSource)
        {
            var token = reconnectSource.Token;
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

                    if (!wantOnline || IsLoggedIn) break;

                    try
                    {
                        if (!steamClient.IsConnected)
                        {
                            var connection = NewCompletionSource();
                            connectionCompletionSource = connection;
                            steamClient.Connect();
                            if (!await WaitForSteamConnectionAsync(connection, TimeSpan.FromSeconds(10), token))
                            {
                                if (!connection.Task.IsCompleted && steamClient.IsConnected)
                                {
                                    steamClient.Disconnect();
                                }

                                delaySeconds = lastLogonResult == EResult.RateLimitExceeded
                                    || lastLogonResult == EResult.AccountLoginDeniedThrottle
                                    ? 1800
                                    : Math.Min(delaySeconds * 2, 60);
                                continue;
                            }
                        }

                        string username = CurrentUsername;
                        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(lastAccountName)) break;

                        var logon = NewCompletionSource();
                        logonCompletionSource = logon;
                        awaitingLogon = true;
                        steamUser.LogOn(new SteamUser.LogOnDetails
                        {
                            Username = lastAccountName,
                            AccessToken = TokenStore.Load(username),
                            ShouldRememberPassword = true,
                            LoginID = lastLoginId,
                        });

                        bool loggedOn = await WaitForLogonAsync(logon, TimeSpan.FromSeconds(20), token);
                        if (loggedOn)
                        {
                            break;
                        }

                        if (ReferenceEquals(logonCompletionSource, logon))
                        {
                            logonCompletionSource = null;
                            awaitingLogon = false;
                        }

                        if (wantOnline && steamClient.IsConnected)
                        {
                            await DisconnectClient();
                        }

                        delaySeconds = lastLogonResult == EResult.RateLimitExceeded
                            || lastLogonResult == EResult.AccountLoginDeniedThrottle
                            ? 1800
                            : Math.Min(delaySeconds * 2, 60);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var logon = logonCompletionSource;
                        if (logon != null)
                        {
                            logon.TrySetResult(false);
                            if (ReferenceEquals(logonCompletionSource, logon))
                            {
                                logonCompletionSource = null;
                            }
                        }
                        awaitingLogon = false;
                        AppLog.Error(ex, "Reconnect attempt failed");
                        delaySeconds = lastLogonResult == EResult.RateLimitExceeded
                            || lastLogonResult == EResult.AccountLoginDeniedThrottle
                            ? 1800
                            : Math.Min(delaySeconds * 2, 60);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("Reconnecting stopped");
            }
            finally
            {
                bool stoppedCurrentReconnect;
                lock (reconnectLock)
                {
                    stoppedCurrentReconnect = ReferenceEquals(reconnectCts, reconnectSource);
                    if (stoppedCurrentReconnect)
                    {
                        reconnectCts = null;
                        reconnecting = false;
                    }
                }

                reconnectSource.Dispose();
                if (stoppedCurrentReconnect) RaiseStateChanged();
            }
        }

        private static async Task<bool> WaitForSteamConnectionAsync(
            TaskCompletionSource<bool> source,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var delay = Task.Delay(timeout, cancellationToken);
            var completed = await Task.WhenAny(source.Task, delay);
            if (completed != source.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            return await source.Task;
        }

        private static async Task<bool> WaitForLogonAsync(
            TaskCompletionSource<bool> source,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var delay = Task.Delay(timeout, cancellationToken);
            var completed = await Task.WhenAny(source.Task, delay);
            if (completed != source.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            return await source.Task;
        }

        private void RunCallbackManager(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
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