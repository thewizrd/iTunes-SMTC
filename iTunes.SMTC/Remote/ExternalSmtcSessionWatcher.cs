using iTunes.SMTC.Logging;
using iTunes.SMTC.Utils;
using NPSMLib;
using System.Diagnostics;

namespace iTunes.SMTC.Remote
{
    public sealed class ExternalSmtcSessionWatcher : IDisposable
    {
        private const string TAG = nameof(ExternalSmtcSessionWatcher);

        private static readonly string CurrentProcessName = GetCurrentProcessNameSafe();
        private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

        private readonly RemoteSessionManager _sessionManager;
        private readonly object _syncLock = new();
        private readonly Dictionary<string, ExternalSmtcSession> _trackedSessions = new(StringComparer.OrdinalIgnoreCase);

        private NowPlayingSessionManager _npsmManager;
        private CancellationTokenSource _startCts;
        private volatile bool _isStarted;
        private volatile bool _disposed;
        private int _syncRequested;
        private int _syncRunning;

        public event EventHandler SessionsChanged;

        public ExternalSmtcSessionWatcher(RemoteSessionManager sessionManager)
        {
            _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        }

        public void Start()
        {
            if (_disposed) return;

            CancellationToken token;
            lock (_syncLock)
            {
                if (_disposed || _isStarted)
                {
                    return;
                }

                _isStarted = true;
                _startCts?.Cancel();
                _startCts?.Dispose();
                _startCts = new CancellationTokenSource();
                token = _startCts.Token;
            }

            _ = InitializeNpsmAsync(token);
        }

        private async Task InitializeNpsmAsync(CancellationToken token)
        {
            var retryDelay = TimeSpan.FromSeconds(15);

            while (_isStarted && !_disposed && !token.IsCancellationRequested)
            {
                var manager = await NpsmHelper.CreateSessionManagerAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

                if (!_isStarted || _disposed || token.IsCancellationRequested)
                {
                    return;
                }

                if (manager != null)
                {
                    bool attached = false;
                    try
                    {
                        manager.SessionListChanged += NpsmManager_SessionListChanged;

                        lock (_syncLock)
                        {
                            if (_isStarted && !_disposed && !token.IsCancellationRequested)
                            {
                                _npsmManager = manager;
                                attached = true;
                            }
                        }

                        if (!attached)
                        {
                            _ = Task.Run(() =>
                            {
                                try { manager.SessionListChanged -= NpsmManager_SessionListChanged; } catch { }
                            });
                            return;
                        }

                        RequestSync();
                        return;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error attaching external SMTC watcher to NPSM");
                        _ = Task.Run(() =>
                        {
                            try { manager.SessionListChanged -= NpsmManager_SessionListChanged; } catch { }
                        });
                    }
                }

                try
                {
                    await Task.Delay(retryDelay, token).ConfigureAwait(false);
                    if (retryDelay < TimeSpan.FromSeconds(30))
                    {
                        retryDelay = TimeSpan.FromSeconds(30);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        public void Stop()
        {
            NowPlayingSessionManager manager;
            CancellationTokenSource cts;
            List<ExternalSmtcSession> toRemove;

            lock (_syncLock)
            {
                _isStarted = false;
                cts = _startCts;
                _startCts = null;
                manager = _npsmManager;
                _npsmManager = null;
                toRemove = _trackedSessions.Values.ToList();
                _trackedSessions.Clear();
            }

            try
            {
                cts?.Cancel();
                cts?.Dispose();
            }
            catch { }

            foreach (var session in toRemove)
            {
                try
                {
                    _sessionManager.UnregisterSession(session.Key);
                }
                catch { }
            }

            if (toRemove.Count > 0)
            {
                SessionsChanged?.Invoke(this, EventArgs.Empty);
            }

            // Offload COM unsubscriptions so a hung NPSM service cannot block the UI thread
            if (manager != null || toRemove.Count > 0)
            {
                _ = Task.Run(() =>
                {
                    if (manager != null)
                    {
                        try
                        {
                            manager.SessionListChanged -= NpsmManager_SessionListChanged;
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(TAG, ex, "Error unsubscribing from NPSM SessionListChanged");
                        }
                    }

                    foreach (var session in toRemove)
                    {
                        try
                        {
                            session.Dispose();
                        }
                        catch { }
                    }
                });
            }
        }

        private void NpsmManager_SessionListChanged(object sender, NowPlayingSessionManagerEventArgs args)
        {
            if (_disposed || !_isStarted) return;

            if (args?.NotificationType == NowPlayingSessionManagerNotificationType.CurrentSessionChanged)
            {
                return;
            }

            RequestSync();
        }

        private void RequestSync()
        {
            if (_disposed) return;

            Interlocked.Exchange(ref _syncRequested, 1);
            if (Interlocked.CompareExchange(ref _syncRunning, 1, 0) != 0)
            {
                return;
            }

            Task.Run(ProcessSyncLoop);
        }

        private void ProcessSyncLoop()
        {
            try
            {
                while (!_disposed && Interlocked.Exchange(ref _syncRequested, 0) != 0)
                {
                    SyncSessions();
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error in external SMTC sync loop");
            }
            finally
            {
                Interlocked.Exchange(ref _syncRunning, 0);

                if (!_disposed && Volatile.Read(ref _syncRequested) != 0)
                {
                    RequestSync();
                }
            }
        }

        private void SyncSessions()
        {
            NowPlayingSessionManager manager;
            lock (_syncLock)
            {
                manager = _npsmManager;
            }

            if (manager == null || _disposed)
            {
                return;
            }

            NowPlayingSession[] npsmSessions;
            try
            {
                npsmSessions = manager.GetSessions() ?? Array.Empty<NowPlayingSession>();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error enumerating NPSM sessions");
                return;
            }

            var matchedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var newlyCreated = new List<ExternalSmtcSession>();
            var removed = new List<ExternalSmtcSession>();

            List<ExternalSmtcSession> existingSnapshot;
            lock (_syncLock)
            {
                existingSnapshot = _trackedSessions.Values.ToList();
            }

            foreach (var npsmSession in npsmSessions)
            {
                if (npsmSession == null || _disposed) continue;

                try
                {
                    var identity = ExtractIdentity(npsmSession);

                    if (ShouldExcludeSession(identity.SourceAppId, identity.Pid, parentAppId: null))
                    {
                        continue;
                    }

                    // Check if already tracked
                    var existing = existingSnapshot.FirstOrDefault(s => s.Matches(identity.SessionInfo, identity.Key));
                    if (existing != null)
                    {
                        matchedKeys.Add(existing.Key);
                        continue;
                    }

                    // Activate data source and also verify ParentApplicationId before accepting
                    MediaPlaybackDataSource dataSource;
                    try
                    {
                        dataSource = npsmSession.ActivateMediaPlaybackDataSource();
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(TAG, ex, $"Failed to activate MediaPlaybackDataSource for {identity.SourceAppId}");
                        continue;
                    }

                    if (dataSource == null) continue;

                    string parentAppId = null;
                    try
                    {
                        parentAppId = dataSource.GetParentApplicationId();
                    }
                    catch { }

                    if (ShouldExcludeSession(identity.SourceAppId, identity.Pid, parentAppId))
                    {
                        continue;
                    }

                    var effectiveAppId = !string.IsNullOrWhiteSpace(identity.SourceAppId)
                        ? identity.SourceAppId
                        : parentAppId;

                    var uniqueKey = EnsureUniqueKey(identity.Key, matchedKeys, newlyCreated);
                    var displayName = ExternalSmtcSession.ResolveDisplayName(effectiveAppId, identity.Pid);

                    var wrapper = new ExternalSmtcSession(
                        key: uniqueKey,
                        displayName: displayName,
                        sourceAppId: effectiveAppId,
                        processId: identity.Pid,
                        session: npsmSession,
                        sessionInfo: identity.SessionInfo,
                        dataSource: dataSource);

                    matchedKeys.Add(wrapper.Key);
                    newlyCreated.Add(wrapper);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error inspecting external NPSM session");
                }
            }

            lock (_syncLock)
            {
                if (_disposed || _npsmManager == null)
                {
                    // Watcher was stopped while syncing: clean up newly created wrappers
                    foreach (var s in newlyCreated)
                    {
                        try { s.Dispose(); } catch { }
                    }
                    return;
                }

                foreach (var kvp in _trackedSessions.ToList())
                {
                    if (!matchedKeys.Contains(kvp.Key))
                    {
                        _trackedSessions.Remove(kvp.Key);
                        removed.Add(kvp.Value);
                    }
                }

                foreach (var created in newlyCreated)
                {
                    _trackedSessions[created.Key] = created;
                }
            }

            foreach (var oldSession in removed)
            {
                Logger.Info(TAG, $"External SMTC session removed: {oldSession.DisplayName} ({oldSession.Key})");
                try { _sessionManager.UnregisterSession(oldSession.Key); } catch { }
                try { oldSession.Dispose(); } catch { }
            }

            foreach (var newSession in newlyCreated)
            {
                Logger.Info(TAG, $"External SMTC session added: {newSession.DisplayName} ({newSession.Key})");
                try { _sessionManager.RegisterSession(newSession); } catch { }
            }

            if (removed.Count > 0 || newlyCreated.Count > 0)
            {
                SessionsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private static string EnsureUniqueKey(
            string baseKey,
            HashSet<string> existingKeys,
            List<ExternalSmtcSession> pending)
        {
            string candidate = baseKey;
            int suffix = 2;

            while (existingKeys.Contains(candidate) ||
                   pending.Any(s => string.Equals(s.Key, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                candidate = $"{baseKey}#{suffix++}";
            }

            return candidate;
        }

        private static SessionIdentity ExtractIdentity(NowPlayingSession session)
        {
            string sourceAppId = null;
            uint pid = 0;
            IntPtr hwnd = IntPtr.Zero;
            NowPlayingSessionInfo info = null;
            string deviceId = null;

            try { sourceAppId = session.SourceAppId; } catch { }
            try { pid = session.PID; } catch { }
            try { hwnd = session.Hwnd; } catch { }

            try
            {
                info = session.GetSessionInfo();
                if (info != null && info.GetInfo(out var infoHwnd, out var infoPid, out var infoDeviceId))
                {
                    if (hwnd == IntPtr.Zero) hwnd = infoHwnd;
                    if (pid == 0) pid = infoPid;
                    deviceId = infoDeviceId;
                }
            }
            catch { }

            var appPart = !string.IsNullOrWhiteSpace(sourceAppId) ? sourceAppId.Trim() : $"pid-{pid}";
            var key = hwnd != IntPtr.Zero
                ? $"smtc:{appPart}:{pid}:{hwnd.ToInt64()}"
                : $"smtc:{appPart}:{pid}";

            if (pid == 0 && hwnd == IntPtr.Zero && !string.IsNullOrWhiteSpace(deviceId))
            {
                key = $"{key}:{deviceId}";
            }

            return new SessionIdentity(key, sourceAppId, pid, hwnd, info);
        }

        internal static bool ShouldExcludeSession(string sourceAppId, uint pid, string parentAppId)
        {
            // Exclude our own process (which hosts the iTunes & Apple Music SMTC publishers)
            if (pid != 0 && pid == CurrentProcessId)
            {
                return true;
            }

            if (MatchesExcludedAppId(sourceAppId) || MatchesExcludedAppId(parentAppId))
            {
                return true;
            }

            if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    var processName = proc.ProcessName;
                    if (MatchesExcludedProcessName(processName))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Process may have exited or be inaccessible
                }
            }

            return false;
        }

        private static bool MatchesExcludedAppId(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
            {
                return false;
            }

            return appId.Contains("iTunes", StringComparison.OrdinalIgnoreCase) ||
                   appId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrWhiteSpace(CurrentProcessName) &&
                    appId.Contains(CurrentProcessName, StringComparison.OrdinalIgnoreCase));
        }

        private static bool MatchesExcludedProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return false;
            }

            return string.Equals(processName, "iTunes", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(processName, "AppleMusic", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(processName, "iTunes.SMTC", StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrWhiteSpace(CurrentProcessName) &&
                    string.Equals(processName, CurrentProcessName, StringComparison.OrdinalIgnoreCase));
        }

        private static string GetCurrentProcessNameSafe()
        {
            try
            {
                using var current = Process.GetCurrentProcess();
                return current.ProcessName;
            }
            catch
            {
                return "iTunes.SMTC";
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        private readonly record struct SessionIdentity(
            string Key,
            string SourceAppId,
            uint Pid,
            IntPtr Hwnd,
            NowPlayingSessionInfo SessionInfo);
    }
}
