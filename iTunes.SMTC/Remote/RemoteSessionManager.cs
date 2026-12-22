using iTunes.SMTC.Logging;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace iTunes.SMTC.Remote
{
    public sealed class RemoteSessionManager : IDisposable
    {
        private const string TAG = nameof(RemoteSessionManager);

        private static readonly Lazy<JsonSerializerOptions> sSerializerOptions = new(() =>
        {
            var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            opts.Converters.Add(new JsonStringEnumConverter());
            return opts;
        }, true);

        private readonly object _lock = new();
        private readonly Dictionary<string, IRemoteMediaSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, TextWriter> _sseClients = new();
        private string _activeSessionKey;
        private string _pinnedSessionKey;

        public SystemVolumeService VolumeService { get; } = new();

        public RemoteSessionManager()
        {
            VolumeService.VolumeStateChanged += VolumeService_VolumeStateChanged;
        }

        public bool HasRegisteredSessions
        {
            get
            {
                lock (_lock)
                {
                    return _sessions.Count > 0;
                }
            }
        }

        public void StartVolumeService()
        {
            VolumeService.Start();
        }

        public void StopVolumeService()
        {
            VolumeService.Stop();
        }

        public void RegisterSession(IRemoteMediaSession session)
        {
            if (session == null || string.IsNullOrWhiteSpace(session.Key))
            {
                return;
            }

            bool switchedToNewSession = false;

            lock (_lock)
            {
                if (_sessions.TryGetValue(session.Key, out var existing))
                {
                    if (ReferenceEquals(existing, session))
                    {
                        return;
                    }

                    UnsubscribeSession(existing);
                }

                _sessions[session.Key] = session;
                SubscribeSession(session);

                var prevActiveKey = _activeSessionKey;
                if (_activeSessionKey == null || (_pinnedSessionKey == null && session.IsPlaying))
                {
                    _activeSessionKey = session.Key;
                }

                var best = SelectBestSessionLocked();
                _activeSessionKey = best?.Key;

                switchedToNewSession = !string.Equals(prevActiveKey, _activeSessionKey, StringComparison.OrdinalIgnoreCase) &&
                                       string.Equals(_activeSessionKey, session.Key, StringComparison.OrdinalIgnoreCase);
            }

            PublishSessionsChanged();

            if (switchedToNewSession)
            {
                _ = PublishActiveSessionStateAsync(session);
            }
        }

        public void UnregisterSession(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            bool wasActive = false;
            IRemoteMediaSession nextActive = null;

            lock (_lock)
            {
                if (_sessions.TryGetValue(key, out var existing))
                {
                    UnsubscribeSession(existing);
                    _sessions.Remove(key);
                }

                if (string.Equals(_pinnedSessionKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    _pinnedSessionKey = null;
                }

                if (string.Equals(_activeSessionKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    wasActive = true;
                    nextActive = SelectBestSessionLocked();
                    _activeSessionKey = nextActive?.Key;
                }
            }

            PublishSessionsChanged();

            if (wasActive)
            {
                _ = PublishActiveSessionStateAsync(nextActive);
            }
        }

        public IReadOnlyList<SessionInfo> GetSessions()
        {
            lock (_lock)
            {
                var active = SelectBestSessionLocked();
                var activeKey = active?.Key;

                return _sessions.Values
                    .Select(s => new SessionInfo
                    {
                        Key = s.Key,
                        DisplayName = s.DisplayName,
                        IsActive = s.IsActive,
                        IsPlaying = s.IsPlaying,
                        IsSelected = string.Equals(s.Key, activeKey, StringComparison.OrdinalIgnoreCase)
                    })
                    .ToList();
            }
        }

        public bool SetActiveSession(string sessionKey)
        {
            if (string.IsNullOrWhiteSpace(sessionKey))
            {
                return false;
            }

            IRemoteMediaSession selected;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(sessionKey, out selected))
                {
                    return false;
                }

                _pinnedSessionKey = selected.Key;
                _activeSessionKey = selected.Key;
            }

            PublishSessionsChanged();
            _ = PublishActiveSessionStateAsync(selected);
            return true;
        }

        public async Task<PlayerStateModel> GetPlayerStateAsync(bool includeArtwork = false, string sessionId = null)
        {
            var session = ResolveSession(sessionId);
            if (session == null)
            {
                return new PlayerStateModel
                {
                    IsPlaying = false,
                    VolumeState = VolumeService.CurrentVolume
                };
            }

            var state = await session.GetPlayerStateAsync(includeArtwork) ?? new PlayerStateModel { IsPlaying = false };
            state.SessionId ??= session.Key;
            state.VolumeState = VolumeService.CurrentVolume ?? state.VolumeState;
            return state;
        }

        public async Task<byte[]> GetArtworkAsync(string sessionId = null)
        {
            var session = ResolveSession(sessionId);
            if (session == null)
            {
                return null;
            }

            return await session.GetArtworkAsync();
        }

        public void SendCommand(RemoteControlCommand command, string sessionId = null)
        {
            var session = ResolveSession(sessionId);
            session?.SendCommand(command);
        }

        public void SetPlaybackPosition(double timeInSeconds, string sessionId = null)
        {
            var session = ResolveSession(sessionId);
            session?.SetPlaybackPosition(timeInSeconds);
        }

        public void UpdateVolume(float volume)
        {
            VolumeService.UpdateVolume(volume);
        }

        public void Mute(bool isMuted = true)
        {
            VolumeService.Mute(isMuted);
        }

        public void AddSseClient(string clientId, TextWriter writer)
        {
            _sseClients.TryAdd(clientId, writer);
        }

        public void RemoveSseClient(string clientId)
        {
            _sseClients.TryRemove(clientId, out _);
        }

        private IRemoteMediaSession ResolveSession(string sessionId = null)
        {
            lock (_lock)
            {
                if (!string.IsNullOrWhiteSpace(sessionId) &&
                    _sessions.TryGetValue(sessionId, out var explicitSession))
                {
                    return explicitSession;
                }

                var best = SelectBestSessionLocked();
                if (best != null)
                {
                    _activeSessionKey = best.Key;
                }

                return best;
            }
        }

        private IRemoteMediaSession SelectBestSessionLocked()
        {
            if (_sessions.Count == 0)
            {
                return null;
            }

            // 0. Honor explicit user-selected session as long as it remains registered
            if (_pinnedSessionKey != null &&
                _sessions.TryGetValue(_pinnedSessionKey, out var pinned))
            {
                return pinned;
            }

            // 1. Prefer the current active session if it is actively playing
            if (_activeSessionKey != null &&
                _sessions.TryGetValue(_activeSessionKey, out var current) &&
                current.IsPlaying)
            {
                return current;
            }

            // 2. Otherwise prefer any playing session
            var playing = _sessions.Values.FirstOrDefault(s => s.IsPlaying);
            if (playing != null)
            {
                return playing;
            }

            // 3. Otherwise keep the current active session if it is still active (e.g. paused with a track loaded)
            if (_activeSessionKey != null &&
                _sessions.TryGetValue(_activeSessionKey, out current) &&
                current.IsActive)
            {
                return current;
            }

            // 4. Otherwise pick any active session
            var active = _sessions.Values.FirstOrDefault(s => s.IsActive);
            if (active != null)
            {
                return active;
            }

            // 5. Fallback to current or first registered session
            if (_activeSessionKey != null && _sessions.TryGetValue(_activeSessionKey, out current))
            {
                return current;
            }

            return _sessions.Values.FirstOrDefault();
        }

        private void SubscribeSession(IRemoteMediaSession session)
        {
            session.TrackChanged += Session_TrackChanged;
            session.PlayerStateChanged += Session_PlayerStateChanged;
            session.ArtworkChanged += Session_ArtworkChanged;
            session.PlaybackPositionChanged += Session_PlaybackPositionChanged;
        }

        private void UnsubscribeSession(IRemoteMediaSession session)
        {
            session.TrackChanged -= Session_TrackChanged;
            session.PlayerStateChanged -= Session_PlayerStateChanged;
            session.ArtworkChanged -= Session_ArtworkChanged;
            session.PlaybackPositionChanged -= Session_PlaybackPositionChanged;
        }

        private void Session_TrackChanged(object sender, PlayerStateModel state)
        {
            if (sender is not IRemoteMediaSession session)
            {
                return;
            }

            IRemoteMediaSession fallbackSession = null;
            bool shouldPublish = false;
            bool sessionsUpdated = false;

            lock (_lock)
            {
                if (!_sessions.ContainsKey(session.Key))
                {
                    return;
                }

                bool isCurrentActive = string.Equals(_activeSessionKey, session.Key, StringComparison.OrdinalIgnoreCase);
                bool hasPinned = _pinnedSessionKey != null && _sessions.ContainsKey(_pinnedSessionKey);
                bool hasTrackOrPlaying = state?.IsPlaying == true || state?.TrackData != null;

                if (hasTrackOrPlaying)
                {
                    // Promote to active if unpinned and it started playing, or if no other session is currently playing
                    bool currentActiveIsPlaying = _activeSessionKey != null &&
                        _sessions.TryGetValue(_activeSessionKey, out var cur) && cur.IsPlaying;

                    if (isCurrentActive)
                    {
                        shouldPublish = true;
                        sessionsUpdated = true;
                    }
                    else if (!hasPinned && (state?.IsPlaying == true || !currentActiveIsPlaying))
                    {
                        _activeSessionKey = session.Key;
                        shouldPublish = true;
                        sessionsUpdated = true;
                    }
                    else
                    {
                        // Background session changed active/playing status; refresh session list badges
                        sessionsUpdated = true;
                    }
                }
                else if (isCurrentActive)
                {
                    sessionsUpdated = true;

                    if (!hasPinned)
                    {
                        // Active session stopped/closed: switch to another active session if one exists
                        fallbackSession = _sessions.Values.FirstOrDefault(s =>
                            !string.Equals(s.Key, session.Key, StringComparison.OrdinalIgnoreCase) && s.IsPlaying)
                            ?? _sessions.Values.FirstOrDefault(s =>
                            !string.Equals(s.Key, session.Key, StringComparison.OrdinalIgnoreCase) && s.IsActive);
                    }

                    if (fallbackSession != null)
                    {
                        _activeSessionKey = fallbackSession.Key;
                    }
                    else
                    {
                        shouldPublish = true;
                    }
                }
                else
                {
                    sessionsUpdated = true;
                }
            }

            if (sessionsUpdated)
            {
                PublishSessionsChanged();
            }

            if (fallbackSession != null)
            {
                _ = PublishActiveSessionStateAsync(fallbackSession);
            }
            else if (shouldPublish)
            {
                var payload = state?.Clone(includeArtwork: true) ?? new PlayerStateModel { IsPlaying = false };
                payload.SessionId = session.Key;
                payload.VolumeState = VolumeService.CurrentVolume ?? payload.VolumeState;
                PublishEvent(new EventMessage(EventType.TrackChange, payload));
            }
        }

        private void Session_PlayerStateChanged(object sender, PlayerStateModel state)
        {
            if (sender is not IRemoteMediaSession session)
            {
                return;
            }

            bool switchedToThisSession = false;
            bool isActiveSession = false;

            lock (_lock)
            {
                if (!_sessions.ContainsKey(session.Key))
                {
                    return;
                }

                isActiveSession = string.Equals(_activeSessionKey, session.Key, StringComparison.OrdinalIgnoreCase);
                bool hasPinned = _pinnedSessionKey != null && _sessions.ContainsKey(_pinnedSessionKey);

                if (!isActiveSession && !hasPinned && state?.IsPlaying == true)
                {
                    _activeSessionKey = session.Key;
                    switchedToThisSession = true;
                    isActiveSession = true;
                }
            }

            PublishSessionsChanged();

            if (switchedToThisSession)
            {
                _ = PublishActiveSessionStateAsync(session);
            }
            else if (isActiveSession && state != null)
            {
                var payload = state.Clone(includeArtwork: state.Artwork != null);
                payload.SessionId = session.Key;
                payload.VolumeState = VolumeService.CurrentVolume ?? payload.VolumeState;
                PublishEvent(new EventMessage(EventType.PlayerStateChanged, payload));
            }
        }

        private void Session_ArtworkChanged(object sender, ArtworkModel artwork)
        {
            if (sender is not IRemoteMediaSession session || !IsCurrentActiveSession(session.Key))
            {
                return;
            }

            PublishEvent(new EventMessage(EventType.ArtworkChanged, artwork));
        }

        private void Session_PlaybackPositionChanged(object sender, TrackModel track)
        {
            if (sender is not IRemoteMediaSession session || !IsCurrentActiveSession(session.Key))
            {
                return;
            }

            PublishEvent(new EventMessage(EventType.PlaybackPositionChanged, track));
        }

        private void VolumeService_VolumeStateChanged(object sender, VolumeState volume)
        {
            PublishEvent(new EventMessage(EventType.VolumeChanged, volume));
        }

        private bool IsCurrentActiveSession(string sessionKey)
        {
            lock (_lock)
            {
                var active = SelectBestSessionLocked();
                return active != null && string.Equals(active.Key, sessionKey, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void PublishSessionsChanged()
        {
            if (_sseClients.IsEmpty)
            {
                return;
            }

            PublishEvent(new EventMessage(EventType.SessionsChanged, GetSessions()));
        }

        private async Task PublishActiveSessionStateAsync(IRemoteMediaSession session)
        {
            try
            {
                PlayerStateModel state;
                if (session != null)
                {
                    state = await session.GetPlayerStateAsync(includeArtwork: true) ?? new PlayerStateModel { IsPlaying = false };
                    state.SessionId ??= session.Key;
                }
                else
                {
                    state = new PlayerStateModel { IsPlaying = false };
                }

                state.VolumeState = VolumeService.CurrentVolume ?? state.VolumeState;
                PublishEvent(new EventMessage(EventType.TrackChange, state));
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error publishing active session state");
            }
        }

        private void PublishEvent(EventMessage @event)
        {
            if (_sseClients.IsEmpty)
            {
                return;
            }

            Task.Run(async () =>
            {
                var data = JsonSerializer.Serialize(@event, sSerializerOptions.Value);

                foreach (var item in _sseClients)
                {
                    var client = item.Value;
                    if (client == null)
                    {
                        _sseClients.TryRemove(item.Key, out _);
                        continue;
                    }

                    try
                    {
                        await client.WriteLineAsync($"data: {data}");
                        await client.WriteLineAsync(); // data terminator (required)
                        await client.FlushAsync();
                    }
                    catch
                    {
                        _sseClients.TryRemove(item.Key, out _);
                    }
                }
            });
        }

        public void Dispose()
        {
            VolumeService.VolumeStateChanged -= VolumeService_VolumeStateChanged;
            VolumeService.Dispose();

            lock (_lock)
            {
                foreach (var session in _sessions.Values)
                {
                    UnsubscribeSession(session);
                }
                _sessions.Clear();
                _activeSessionKey = null;
                _pinnedSessionKey = null;
            }

            _sseClients.Clear();
        }
    }
}
