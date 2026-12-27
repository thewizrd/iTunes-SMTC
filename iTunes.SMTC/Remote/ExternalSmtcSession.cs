using iTunes.SMTC.Logging;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using NPSMLib;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media;

namespace iTunes.SMTC.Remote
{
    public sealed class ExternalSmtcSession : IRemoteMediaSession, IDisposable
    {
        private const string TAG = nameof(ExternalSmtcSession);

        private readonly object _lock = new();
        private readonly NowPlayingSession _session;
        private readonly NowPlayingSessionInfo _sessionInfo;
        private MediaPlaybackDataSource _dataSource;
        private volatile bool _disposed;

        private TrackModel _currentTrack;
        private byte[] _currentArtwork;
        private string _currentTrackKey;

        private bool _isPlaying;
        private PlayPauseStopButtonState _playPauseStopButtonState = PlayPauseStopButtonState.Unknown;
        private bool _shuffleEnabled;
        private bool _shuffleSupported;
        private MediaPlaybackAutoRepeatMode _repeatMode = MediaPlaybackAutoRepeatMode.None;
        private bool _repeatSupported;
        private bool _skipBackEnabled;
        private bool _skipForwardEnabled;
        private bool _seekSupported;
        private bool _seekEnabled;
        private bool _playEnabled;
        private bool _pauseEnabled;
        private bool _playPauseToggleEnabled;
        private bool _stopEnabled;
        private double _playbackRate = 1.0;

        private TimeSpan _timelineStart = TimeSpan.Zero;
        private TimeSpan _timelineEnd = TimeSpan.Zero;
        private TimeSpan _timelineMinSeek = TimeSpan.Zero;
        private TimeSpan _timelineMaxSeek = TimeSpan.Zero;
        private TimeSpan _timelinePosition = TimeSpan.Zero;
        private DateTime _timelineUpdatedUtc = DateTime.MinValue;

        public string Key { get; }
        public string DisplayName { get; }
        public string SourceAppId { get; }
        public uint ProcessId { get; }

        public bool IsActive
        {
            get
            {
                if (_disposed) return false;
                lock (_lock)
                {
                    return _isPlaying || _currentTrack != null;
                }
            }
        }

        public bool IsPlaying => !_disposed && _isPlaying;

        public event EventHandler<PlayerStateModel> TrackChanged;
        public event EventHandler<PlayerStateModel> PlayerStateChanged;
        public event EventHandler<ArtworkModel> ArtworkChanged;
        public event EventHandler<TrackModel> PlaybackPositionChanged;

        public ExternalSmtcSession(
            string key,
            string displayName,
            string sourceAppId,
            uint processId,
            NowPlayingSession session,
            NowPlayingSessionInfo sessionInfo,
            MediaPlaybackDataSource dataSource)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Media Player" : displayName;
            SourceAppId = sourceAppId;
            ProcessId = processId;
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _sessionInfo = sessionInfo;
            _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

            RefreshAll(emitEvents: false);
            _dataSource.MediaPlaybackDataChanged += DataSource_MediaPlaybackDataChanged;
        }

        public bool Matches(NowPlayingSessionInfo otherInfo, string candidateKey)
        {
            if (otherInfo != null && _sessionInfo != null)
            {
                try
                {
                    if (_sessionInfo.Equals(otherInfo))
                    {
                        return true;
                    }
                }
                catch { }
            }

            return string.Equals(Key, candidateKey, StringComparison.OrdinalIgnoreCase);
        }

        public Task<PlayerStateModel> GetPlayerStateAsync(bool includeArtwork = false)
        {
            if (_disposed)
            {
                return Task.FromResult(new PlayerStateModel
                {
                    SessionId = Key,
                    IsPlaying = false
                });
            }

            lock (_lock)
            {
                return Task.FromResult(BuildSnapshotLocked(includeArtwork));
            }
        }

        public Task<byte[]> GetArtworkAsync()
        {
            if (_disposed)
            {
                return Task.FromResult<byte[]>(null);
            }

            lock (_lock)
            {
                return Task.FromResult(_currentArtwork);
            }
        }

        public void SendCommand(RemoteControlCommand command)
        {
            if (_disposed) return;

            var source = _dataSource;
            if (source == null) return;

            try
            {
                switch (command)
                {
                    case RemoteControlCommand.PlayPauseStop:
                        {
                            bool isPlaying;
                            bool playEnabled;
                            bool pauseEnabled;
                            bool toggleEnabled;
                            bool stopEnabled;

                            lock (_lock)
                            {
                                isPlaying = _isPlaying;
                                playEnabled = _playEnabled;
                                pauseEnabled = _pauseEnabled;
                                toggleEnabled = _playPauseToggleEnabled;
                                stopEnabled = _stopEnabled;
                            }

                            if (isPlaying)
                            {
                                if (pauseEnabled)
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.Pause);
                                }
                                else if (toggleEnabled)
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.PlayPauseToggle);
                                }
                                else if (stopEnabled)
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.Stop);
                                }
                                else
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.PlayPauseToggle);
                                }
                            }
                            else
                            {
                                if (playEnabled)
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.Play);
                                }
                                else
                                {
                                    source.SendMediaPlaybackCommand(MediaPlaybackCommands.PlayPauseToggle);
                                }
                            }
                        }
                        break;

                    case RemoteControlCommand.SkipBack:
                        source.SendMediaPlaybackCommand(MediaPlaybackCommands.Previous);
                        break;

                    case RemoteControlCommand.SkipForward:
                        source.SendMediaPlaybackCommand(MediaPlaybackCommands.Next);
                        break;

                    case RemoteControlCommand.Shuffle:
                        {
                            bool supported;
                            bool nextShuffle;
                            lock (_lock)
                            {
                                supported = _shuffleSupported;
                                nextShuffle = !_shuffleEnabled;
                            }

                            if (supported)
                            {
                                source.SendShuffleEnabledChangeRequest(nextShuffle);
                            }
                        }
                        break;

                    case RemoteControlCommand.Repeat:
                        {
                            bool supported;
                            MediaPlaybackAutoRepeatMode currentMode;
                            lock (_lock)
                            {
                                supported = _repeatSupported;
                                currentMode = _repeatMode;
                            }

                            if (supported)
                            {
                                var nextMode = currentMode switch
                                {
                                    MediaPlaybackAutoRepeatMode.None => MediaPlaybackRepeatMode.List,
                                    MediaPlaybackAutoRepeatMode.List => MediaPlaybackRepeatMode.Track,
                                    MediaPlaybackAutoRepeatMode.Track => MediaPlaybackRepeatMode.None,
                                    _ => MediaPlaybackRepeatMode.None
                                };

                                source.SendRepeatModeChangeRequest(nextMode);
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, $"Error sending command {command} to external SMTC session {DisplayName} ({Key})");
            }
        }

        public void SetPlaybackPosition(double timeInSeconds)
        {
            if (_disposed || !double.IsFinite(timeInSeconds) || timeInSeconds < 0) return;

            var source = _dataSource;
            if (source == null) return;

            try
            {
                TimeSpan target;
                lock (_lock)
                {
                    if (!_seekEnabled)
                    {
                        return;
                    }

                    target = _timelineStart + TimeSpan.FromSeconds(timeInSeconds);

                    if (_timelineMaxSeek > _timelineMinSeek)
                    {
                        if (target < _timelineMinSeek) target = _timelineMinSeek;
                        if (target > _timelineMaxSeek) target = _timelineMaxSeek;
                    }
                    else if (_timelineEnd > _timelineStart)
                    {
                        if (target < _timelineStart) target = _timelineStart;
                        if (target > _timelineEnd) target = _timelineEnd;
                    }
                }

                source.SendPlaybackPositionChangeRequest(target);
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, $"Error seeking external SMTC session {DisplayName} ({Key})");
            }
        }

        private void DataSource_MediaPlaybackDataChanged(object sender, MediaPlaybackDataChangedArgs e)
        {
            if (_disposed || e?.MediaPlaybackDataSource == null) return;

            try
            {
                var source = e.MediaPlaybackDataSource;
                switch (e.DataChangedEvent)
                {
                    case MediaPlaybackDataChangedEvent.MediaInfoChanged:
                        UpdateMediaInfo(source, emitEvents: true);
                        break;

                    case MediaPlaybackDataChangedEvent.PlaybackInfoChanged:
                        UpdatePlaybackInfo(source, emitEvents: true);
                        break;

                    case MediaPlaybackDataChangedEvent.TimelinePropertiesChanged:
                        UpdateTimeline(source, emitEvents: true);
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, $"Error handling NPSM data change for {DisplayName} ({Key})");
            }
        }

        private void RefreshAll(bool emitEvents)
        {
            var source = _dataSource;
            if (source == null || _disposed) return;

            try { UpdatePlaybackInfo(source, emitEvents: false); } catch { }
            try { UpdateTimeline(source, emitEvents: false); } catch { }
            try { UpdateMediaInfo(source, emitEvents: emitEvents); } catch { }
        }

        private void UpdateMediaInfo(MediaPlaybackDataSource source, bool emitEvents)
        {
            MediaObjectInfo info;
            try
            {
                info = source.GetMediaObjectInfo();
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, $"Error reading MediaObjectInfo for {DisplayName}");
                return;
            }

            var title = NullIfWhiteSpace(info.Title);
            var artist = NullIfWhiteSpace(info.Artist) ?? NullIfWhiteSpace(info.AlbumArtist);
            var album = NullIfWhiteSpace(info.AlbumTitle);
            bool isEmpty = title == null && artist == null && album == null;

            byte[] thumbnailBytes = null;
            if (!isEmpty)
            {
                try
                {
                    using var stream = source.GetThumbnailStream();
                    thumbnailBytes = ReadStreamBytes(stream);
                }
                catch (Exception ex)
                {
                    Logger.Debug(TAG, ex, $"Error reading thumbnail for {DisplayName}");
                }
            }

            // Refresh timeline/playback info alongside a track update so TrackChanged carries accurate state
            bool isNewTrack;
            bool artworkChanged = false;
            PlayerStateModel trackSnapshot = null;

            lock (_lock)
            {
                var newKey = isEmpty ? null : $"{title}|{artist}|{album}";
                isNewTrack = !string.Equals(_currentTrackKey, newKey, StringComparison.Ordinal);

                if (isEmpty)
                {
                    _currentTrackKey = null;
                    _currentTrack = null;
                    _currentArtwork = null;
                }
                else
                {
                    _currentTrackKey = newKey;
                    int duration = ComputeDurationSecondsLocked();
                    int progress = ComputeCurrentPositionSecondsLocked(duration);
                    _currentTrack = new TrackModel
                    {
                        Name = title,
                        Artist = artist,
                        Album = album,
                        Duration = duration,
                        Progress = progress
                    };

                    if (isNewTrack)
                    {
                        _currentArtwork = thumbnailBytes;
                    }
                    else if (thumbnailBytes != null &&
                             (_currentArtwork == null || !thumbnailBytes.AsSpan().SequenceEqual(_currentArtwork)))
                    {
                        _currentArtwork = thumbnailBytes;
                        artworkChanged = true;
                    }
                }
            }

            if (isNewTrack)
            {
                try { UpdateTimeline(source, emitEvents: false); } catch { }
                try { UpdatePlaybackInfo(source, emitEvents: false); } catch { }

                lock (_lock)
                {
                    trackSnapshot = BuildSnapshotLocked(includeArtwork: true);
                }

                if (emitEvents && TrackChanged?.HasListeners() == true)
                {
                    TrackChanged?.Invoke(this, trackSnapshot);
                }
            }
            else if (artworkChanged && emitEvents && ArtworkChanged?.HasListeners() == true)
            {
                ArtworkChanged?.Invoke(this, new ArtworkModel { Artwork = thumbnailBytes });
            }
        }

        private void UpdatePlaybackInfo(MediaPlaybackDataSource source, bool emitEvents)
        {
            MediaPlaybackInfo info;
            try
            {
                info = source.GetMediaPlaybackInfo();
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, $"Error reading MediaPlaybackInfo for {DisplayName}");
                return;
            }

            var caps = info.PlaybackCaps;
            var validProps = info.PropsValid;

            bool newIsPlaying = validProps.HasFlag(MediaPlaybackProps.State) &&
                                info.PlaybackState == MediaPlaybackState.Playing;
            bool newPlayEnabled = caps.HasFlag(MediaPlaybackCapabilities.Play);
            bool newPauseEnabled = caps.HasFlag(MediaPlaybackCapabilities.Pause);
            bool newToggleEnabled = caps.HasFlag(MediaPlaybackCapabilities.PlayPauseToggle);
            bool newStopEnabled = caps.HasFlag(MediaPlaybackCapabilities.Stop);

            PlayPauseStopButtonState newPlayPauseState;
            if (newIsPlaying)
            {
                newPlayPauseState = (!newPauseEnabled && !newToggleEnabled && newStopEnabled)
                    ? PlayPauseStopButtonState.Stop
                    : PlayPauseStopButtonState.Pause;
            }
            else
            {
                newPlayPauseState = PlayPauseStopButtonState.Play;
            }

            bool newSkipBack = caps.HasFlag(MediaPlaybackCapabilities.Previous);
            bool newSkipForward = caps.HasFlag(MediaPlaybackCapabilities.Next);
            bool newSeekCap = caps.HasFlag(MediaPlaybackCapabilities.PlaybackPosition);
            bool newShuffleSupported = caps.HasFlag(MediaPlaybackCapabilities.Shuffle);
            bool newShuffleEnabled = validProps.HasFlag(MediaPlaybackProps.ShuffleEnabled) && info.ShuffleEnabled;
            bool newRepeatSupported = caps.HasFlag(MediaPlaybackCapabilities.Repeat);
            var newRepeatMode = validProps.HasFlag(MediaPlaybackProps.AutoRepeatMode)
                ? info.RepeatMode switch
                {
                    MediaPlaybackRepeatMode.Track => MediaPlaybackAutoRepeatMode.Track,
                    MediaPlaybackRepeatMode.List => MediaPlaybackAutoRepeatMode.List,
                    _ => MediaPlaybackAutoRepeatMode.None
                }
                : MediaPlaybackAutoRepeatMode.None;
            double newRate = validProps.HasFlag(MediaPlaybackProps.PlaybackRate) && info.PlaybackRate > 0
                ? info.PlaybackRate
                : 1.0;

            bool changed;
            PlayerStateModel snapshot = null;

            lock (_lock)
            {
                int duration = ComputeDurationSecondsLocked();
                bool newSeekEnabled = newSeekCap && duration > 0;

                // Freeze extrapolated position when pausing so position doesn't jump backwards
                if (_isPlaying && !newIsPlaying)
                {
                    int currentSeconds = ComputeCurrentPositionSecondsLocked(duration);
                    _timelinePosition = _timelineStart + TimeSpan.FromSeconds(currentSeconds);
                    _timelineUpdatedUtc = DateTime.UtcNow;
                }
                else if (!_isPlaying && newIsPlaying)
                {
                    _timelineUpdatedUtc = DateTime.UtcNow;
                }

                changed = _isPlaying != newIsPlaying ||
                          _playPauseStopButtonState != newPlayPauseState ||
                          _skipBackEnabled != newSkipBack ||
                          _skipForwardEnabled != newSkipForward ||
                          _seekEnabled != newSeekEnabled ||
                          _shuffleEnabled != newShuffleEnabled ||
                          _repeatMode != newRepeatMode;

                _isPlaying = newIsPlaying;
                _playPauseStopButtonState = newPlayPauseState;
                _playEnabled = newPlayEnabled;
                _pauseEnabled = newPauseEnabled;
                _playPauseToggleEnabled = newToggleEnabled;
                _stopEnabled = newStopEnabled;
                _skipBackEnabled = newSkipBack;
                _skipForwardEnabled = newSkipForward;
                _seekSupported = newSeekCap;
                _seekEnabled = newSeekEnabled;
                _shuffleSupported = newShuffleSupported;
                _shuffleEnabled = newShuffleEnabled;
                _repeatSupported = newRepeatSupported;
                _repeatMode = newRepeatMode;
                _playbackRate = newRate;

                if (changed && emitEvents)
                {
                    snapshot = BuildSnapshotLocked(includeArtwork: false);
                }
            }

            if (snapshot != null && PlayerStateChanged?.HasListeners() == true)
            {
                PlayerStateChanged?.Invoke(this, snapshot);
            }
        }

        private void UpdateTimeline(MediaPlaybackDataSource source, bool emitEvents)
        {
            MediaTimelineProperties timeline;
            try
            {
                timeline = source.GetMediaTimelineProperties();
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, $"Error reading MediaTimelineProperties for {DisplayName}");
                return;
            }

            bool durationOrSeekChanged = false;
            bool positionChanged = false;
            PlayerStateModel stateSnapshot = null;
            TrackModel trackSnapshot = null;

            lock (_lock)
            {
                int prevDuration = _currentTrack?.Duration ?? ComputeDurationSecondsLocked();
                int prevProgress = _currentTrack?.Progress ?? ComputeCurrentPositionSecondsLocked(prevDuration);
                bool prevSeekEnabled = _seekEnabled;

                _timelineStart = timeline.StartTime;
                _timelineEnd = timeline.EndTime;
                _timelineMinSeek = timeline.MinSeekTime;
                _timelineMaxSeek = timeline.MaxSeekTime;
                _timelinePosition = timeline.Position;

                var setTime = timeline.PositionSetFileTime;
                _timelineUpdatedUtc = (setTime > DateTime.MinValue && setTime.Year >= 2000)
                    ? ToUtcSafe(setTime)
                    : DateTime.UtcNow;

                int newDuration = ComputeDurationSecondsLocked();
                int newProgress = ComputeCurrentPositionSecondsLocked(newDuration);

                _seekEnabled = _seekSupported && newDuration > 0;

                if (_currentTrack != null)
                {
                    _currentTrack.Duration = newDuration;
                    _currentTrack.Progress = newProgress;
                }

                durationOrSeekChanged = prevDuration != newDuration || prevSeekEnabled != _seekEnabled;
                positionChanged = _currentTrack != null && Math.Abs(prevProgress - newProgress) >= 1;

                if (emitEvents)
                {
                    if (durationOrSeekChanged)
                    {
                        stateSnapshot = BuildSnapshotLocked(includeArtwork: false);
                    }
                    else if (positionChanged && _currentTrack != null)
                    {
                        trackSnapshot = new TrackModel
                        {
                            Name = _currentTrack.Name,
                            Artist = _currentTrack.Artist,
                            Album = _currentTrack.Album,
                            Duration = _currentTrack.Duration,
                            Progress = _currentTrack.Progress
                        };
                    }
                }
            }

            if (stateSnapshot != null && PlayerStateChanged?.HasListeners() == true)
            {
                PlayerStateChanged?.Invoke(this, stateSnapshot);
            }
            else if (trackSnapshot != null && PlaybackPositionChanged?.HasListeners() == true)
            {
                PlaybackPositionChanged?.Invoke(this, trackSnapshot);
            }
        }

        private PlayerStateModel BuildSnapshotLocked(bool includeArtwork)
        {
            TrackModel track = null;
            if (_currentTrack != null)
            {
                int duration = ComputeDurationSecondsLocked();
                int progress = ComputeCurrentPositionSecondsLocked(duration);
                track = new TrackModel
                {
                    Name = _currentTrack.Name,
                    Artist = _currentTrack.Artist,
                    Album = _currentTrack.Album,
                    Duration = duration,
                    Progress = progress
                };
            }

            return new PlayerStateModel
            {
                SessionId = Key,
                IsPlaying = _isPlaying,
                PlayPauseStopButtonState = _playPauseStopButtonState,
                ShuffleEnabled = _shuffleEnabled,
                RepeatMode = _repeatMode,
                SkipBackEnabled = _skipBackEnabled,
                SkipForwardEnabled = _skipForwardEnabled,
                SeekEnabled = _seekEnabled && track != null && track.Duration > 0,
                IsRadio = false,
                TrackData = track,
                Artwork = (includeArtwork && track != null) ? _currentArtwork : null
            };
        }

        private int ComputeDurationSecondsLocked()
        {
            var span = _timelineEnd > _timelineStart
                ? _timelineEnd - _timelineStart
                : _timelineEnd;

            if (span <= TimeSpan.Zero || span > TimeSpan.FromDays(7))
            {
                return 0;
            }

            return (int)Math.Round(span.TotalSeconds);
        }

        private int ComputeCurrentPositionSecondsLocked(int durationSeconds)
        {
            var pos = _timelinePosition >= _timelineStart
                ? _timelinePosition - _timelineStart
                : _timelinePosition;

            if (pos < TimeSpan.Zero)
            {
                pos = TimeSpan.Zero;
            }

            if (_isPlaying && _timelineUpdatedUtc > DateTime.MinValue)
            {
                var elapsed = DateTime.UtcNow - _timelineUpdatedUtc;
                if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(12))
                {
                    var rate = _playbackRate > 0 ? _playbackRate : 1.0;
                    pos += TimeSpan.FromSeconds(elapsed.TotalSeconds * rate);
                }
            }

            double seconds = Math.Max(0, pos.TotalSeconds);
            if (durationSeconds > 0)
            {
                seconds = Math.Min(seconds, durationSeconds);
            }

            return (int)Math.Round(seconds);
        }

        private static DateTime ToUtcSafe(DateTime dt) => dt.Kind switch
        {
            DateTimeKind.Utc => dt,
            DateTimeKind.Local => dt.ToUniversalTime(),
            _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
        };

        private static string NullIfWhiteSpace(string value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static byte[] ReadStreamBytes(Stream stream)
        {
            if (stream == null) return null;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.Length > 0 ? ms.ToArray() : null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            var source = Interlocked.Exchange(ref _dataSource, null);
            if (source != null)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        source.MediaPlaybackDataChanged -= DataSource_MediaPlaybackDataChanged;
                    }
                    catch { }
                });
            }
        }

        internal static string ResolveDisplayName(string sourceAppId, uint pid)
        {
            // 1. UWP / MSIX AUMID via Shell AppsFolder
            if (!string.IsNullOrWhiteSpace(sourceAppId) && sourceAppId.Contains('!'))
            {
                var shellName = TryGetShellAppDisplayName(sourceAppId);
                if (!string.IsNullOrWhiteSpace(shellName))
                {
                    return shellName;
                }
            }

            // 2. Win32 process metadata
            if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    var procName = proc.ProcessName;

                    if (!string.Equals(procName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var fvi = proc.MainModule?.FileVersionInfo;
                            var desc = NullIfWhiteSpace(fvi?.FileDescription);
                            if (desc != null && !IsGenericWindowsDescription(desc))
                            {
                                return desc;
                            }

                            var product = NullIfWhiteSpace(fvi?.ProductName);
                            if (product != null && !IsGenericWindowsDescription(product))
                            {
                                return product;
                            }
                        }
                        catch { }

                        if (!string.IsNullOrWhiteSpace(procName))
                        {
                            return procName;
                        }
                    }
                }
                catch { }
            }

            // 3. Fallback parsing from SourceAppId
            if (!string.IsNullOrWhiteSpace(sourceAppId))
            {
                if (sourceAppId.Contains('!'))
                {
                    var parts = sourceAppId.Split('!', 2);
                    var entryPoint = parts.Length > 1 ? parts[1] : null;
                    if (!string.IsNullOrWhiteSpace(entryPoint) &&
                        !string.Equals(entryPoint, "App", StringComparison.OrdinalIgnoreCase))
                    {
                        var lastDot = entryPoint.LastIndexOf('.');
                        var cleaned = lastDot >= 0 && lastDot < entryPoint.Length - 1
                            ? entryPoint[(lastDot + 1)..]
                            : entryPoint;
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            return cleaned;
                        }
                    }

                    var pkgPart = parts[0];
                    var underscore = pkgPart.IndexOf('_');
                    if (underscore > 0)
                    {
                        pkgPart = pkgPart[..underscore];
                    }
                    var dot = pkgPart.LastIndexOf('.');
                    if (dot >= 0 && dot < pkgPart.Length - 1)
                    {
                        pkgPart = pkgPart[(dot + 1)..];
                    }
                    if (!string.IsNullOrWhiteSpace(pkgPart))
                    {
                        return pkgPart;
                    }
                }

                try
                {
                    var fileName = Path.GetFileNameWithoutExtension(sourceAppId);
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        return fileName;
                    }
                }
                catch { }

                return sourceAppId;
            }

            return "Media Player";
        }

        private static bool IsGenericWindowsDescription(string text)
        {
            return text.Contains("Application Frame Host", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Windows Operating System", StringComparison.OrdinalIgnoreCase);
        }

        private static string TryGetShellAppDisplayName(string aumid)
        {
            IShellItem shellItem = null;
            IntPtr namePtr = IntPtr.Zero;
            try
            {
                var iid = typeof(IShellItem).GUID;
                int hr = SHCreateItemFromParsingName($"shell:AppsFolder\\{aumid}", IntPtr.Zero, ref iid, out shellItem);
                if (hr == 0 && shellItem != null)
                {
                    hr = shellItem.GetDisplayName(SIGDN_NORMALDISPLAY, out namePtr);
                    if (hr == 0 && namePtr != IntPtr.Zero)
                    {
                        return NullIfWhiteSpace(Marshal.PtrToStringUni(namePtr));
                    }
                }
            }
            catch { }
            finally
            {
                if (namePtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(namePtr);
                }

                if (shellItem != null)
                {
                    try { Marshal.ReleaseComObject(shellItem); } catch { }
                }
            }

            return null;
        }

        private const uint SIGDN_NORMALDISPLAY = 0x00000000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            int GetParent(out IShellItem ppsi);
            int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            int Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
