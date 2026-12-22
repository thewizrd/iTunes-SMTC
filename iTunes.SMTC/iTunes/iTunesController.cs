using iTunes.SMTC.iTunes.Extensions;
using iTunes.SMTC.iTunes.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Utils;
using iTunesLib;
using Microsoft.Toolkit.Uwp.Notifications;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media;
using Windows.Storage.Streams;
using Windows.System;
using AMWindow = iTunes.SMTC.AppleMusic.Model.AMWindow;
using Timer = System.Timers.Timer;

namespace iTunes.SMTC.iTunes
{
    public partial class iTunesController : BaseController
    {
        private const string TAG = nameof(iTunesController);

        private const int RPC_S_SERVER_UNAVAILABLE = unchecked((int)0x800706BA);
        private const int RPC_S_CALL_FAILED = unchecked((int)0x800706BE);
        private const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
        private const int RPC_E_SERVERFAULT = unchecked((int)0x80010105);

        private readonly object _disconnectLock = new();

        private bool _isPlaying = false;
        private bool _metadataEmpty = true;
        private bool _hasArtwork = false;
        private bool _fallbackArtworkAttempted = false;
        private int _artworkRetryCount = 0;
        private int _smtcUpdateId = 0;
        private volatile bool _isStopped = true;
        private int _isPolling = 0;

        private iTunesApp _iTunesApp;
        private TrackMetadata _currentTrack;
        private readonly DispatcherQueueController iTunesDispatcherCtrl;
        private readonly DispatcherQueue iTunesDispatcher;
        private readonly iTunesFlaUIArtwork _flaUiArtwork = new();

        private DispatcherQueueTimer _timelineTimer;
        private Timer _statusTimer;
        private Timer _delayStartTimer;

        private Uri _artworkUri;
        private string _artworkDirectory;
        private byte[] _lastFlaUiArtworkBytes;

        private CancellationTokenSource cts = null;
        private CancellationTokenSource _fallbackArtworkCts = null;

        public override string Key => "iTunes";
        public override bool IsEnabled => Settings.EnableiTunesController;

        public iTunesController() : base()
        {
            iTunesDispatcherCtrl = DispatcherQueueController.CreateOnDedicatedThread();
            iTunesDispatcher = iTunesDispatcherCtrl.DispatcherQueue;
        }

        protected override string GetNotificationTag() => "iTunes.SMTC";

        public override void Initialize()
        {
            base.Initialize();
            InitializeiTunesController();
        }

        public override void Destroy()
        {
            _isStopped = true;
            base.Destroy();
            RemoveEvents();
            DisconnectiTunes(wasAlive: true, stop: true);
        }

        private void RestartStatusTimer()
        {
            if (!_isStopped)
            {
                try
                {
                    _statusTimer?.Start();
                }
                catch { }
            }
        }

        private void SetCurrentTrack(TrackMetadata track)
        {
            if (!ReferenceEquals(_currentTrack, track))
            {
                _currentTrack?.Dispose();
                _currentTrack = track;
            }
        }

        private static bool IsSameTrack(TrackMetadata a, TrackMetadata b)
        {
            if (a == null || b == null)
            {
                return false;
            }

            if (a.IsInLibrary && b.IsInLibrary)
            {
                return a.DatabaseID == b.DatabaseID;
            }

            // Non-library Apple Music tracks can report transient or zero DatabaseIDs across COM calls;
            // compare metadata fields instead so the same song isn't treated as a new track on every poll.
            return string.Equals(a.Name, b.Name, StringComparison.Ordinal) &&
                   string.Equals(a.Artist, b.Artist, StringComparison.Ordinal) &&
                   string.Equals(a.Album, b.Album, StringComparison.Ordinal);
        }

        private void CancelFallbackArtwork()
        {
            var old = Interlocked.Exchange(ref _fallbackArtworkCts, null);
            try
            {
                old?.Cancel();
                old?.Dispose();
            }
            catch { }
        }

        private void QueueFallbackArtwork(TrackMetadata track, bool deferTrackChanged = false)
        {
            if (track == null || track.IsInLibrary || _fallbackArtworkAttempted || _isStopped)
            {
                if (deferTrackChanged)
                {
                    var fallbackSnapshot = UpdateRemoteStateSnapshot(track, _isPlaying, null, updateArtwork: true);
                    NotifyTrackChanged(fallbackSnapshot);
                }
                return;
            }

            _fallbackArtworkAttempted = true;
            CancelFallbackArtwork();

            var fallbackCts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _fallbackArtworkCts, fallbackCts);
            try
            {
                previous?.Cancel();
                previous?.Dispose();
            }
            catch { }

            var token = fallbackCts.Token;
            var artist = track.Artist;
            var album = track.Album;
            var name = track.Name;
            var duration = track.Duration;
            var trackNumber = track.TrackNumber;
            var previousTrackBytes = _lastFlaUiArtworkBytes;
            int trackChangedSent = deferTrackChanged ? 0 : 1;

            void ApplyIfStillCurrent(byte[] capturedBytes)
            {
                iTunesDispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        if (token.IsCancellationRequested || _isStopped || _currentTrack == null)
                        {
                            return;
                        }

                        if (!string.Equals(_currentTrack.Name, name, StringComparison.Ordinal) ||
                            !string.Equals(_currentTrack.Artist, artist, StringComparison.Ordinal) ||
                            !string.Equals(_currentTrack.Album, album, StringComparison.Ordinal))
                        {
                            return;
                        }

                        SaveArtworkBytes(capturedBytes);
                        _hasArtwork = true;
                        UpdateSMTCDisplay(_currentTrack, capturedBytes);

                        if (Interlocked.Exchange(ref trackChangedSent, 1) == 0)
                        {
                            // Send TrackChange once with the fetched artwork attached so Android doesn't flash placeholder art
                            var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying, capturedBytes, updateArtwork: true);
                            NotifyTrackChanged(snapshot);
                        }
                        else
                        {
                            UpdateRemoteArtwork(capturedBytes);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(TAG, ex, "Error applying fallback iTunes artwork");
                    }
                });
            }

            void EmitDeferredTrackChangedIfPending()
            {
                if (Interlocked.Exchange(ref trackChangedSent, 1) != 0)
                {
                    return;
                }

                iTunesDispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        if (token.IsCancellationRequested || _isStopped || _currentTrack == null)
                        {
                            return;
                        }

                        if (!string.Equals(_currentTrack.Name, name, StringComparison.Ordinal) ||
                            !string.Equals(_currentTrack.Artist, artist, StringComparison.Ordinal) ||
                            !string.Equals(_currentTrack.Album, album, StringComparison.Ordinal))
                        {
                            return;
                        }

                        var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying, _hasArtwork ? _currentArtworkBytes : null, updateArtwork: false);
                        NotifyTrackChanged(snapshot);
                    }
                    catch { }
                });
            }

            // Ensure remote clients receive TrackChange within 700ms even if lookup is slow or falls back to FlaUI
            if (deferTrackChanged)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(700, token);
                        EmitDeferredTrackChangedIfPending();
                    }
                    catch (OperationCanceledException) { }
                });
            }

            Task.Run(async () =>
            {
                try
                {
                    // 1. Primary fallback: Apple Music web search (music.apple.com) -> 2. Secondary fallback: iTunes Search API
                    var onlineBytes = await iTunesArtworkLookup.FetchArtworkAsync(
                        artist,
                        album,
                        name,
                        duration,
                        trackNumber,
                        token);

                    if (token.IsCancellationRequested || _isStopped)
                    {
                        return;
                    }

                    if (onlineBytes != null && onlineBytes.Length > 0)
                    {
                        ApplyIfStillCurrent(onlineBytes);
                        return;
                    }

                    // 3. Final backup: FlaUI LCD artwork capture from the iTunes window
                    int[] delaysMs = [250, 650, 1200];
                    byte[] appliedBytes = null;

                    foreach (var delayMs in delaysMs)
                    {
                        await Task.Delay(delayMs, token);

                        if (token.IsCancellationRequested || _isStopped)
                        {
                            return;
                        }

                        var bytes = _flaUiArtwork.CaptureArtwork();
                        if (bytes == null || bytes.Length == 0)
                        {
                            continue;
                        }

                        bool sameAsPreviousTrack = previousTrackBytes != null && bytes.AsSpan().SequenceEqual(previousTrackBytes);
                        if (sameAsPreviousTrack && appliedBytes == null)
                        {
                            continue;
                        }

                        if (appliedBytes != null && bytes.AsSpan().SequenceEqual(appliedBytes))
                        {
                            break;
                        }

                        appliedBytes = bytes;
                        _lastFlaUiArtworkBytes = bytes;
                        ApplyIfStillCurrent(bytes);
                    }

                    // If no artwork was found at all, ensure deferred TrackChanged is still sent
                    EmitDeferredTrackChangedIfPending();
                }
                catch (OperationCanceledException)
                {
                    // Track changed or stopped
                }
                catch (Exception ex)
                {
                    Logger.Debug(TAG, ex, "Error in fallback iTunes artwork retrieval");
                    EmitDeferredTrackChangedIfPending();
                }
            });
        }

        private static bool IsComDisconnected(COMException ex)
        {
            return ex.HResult is RPC_S_SERVER_UNAVAILABLE
                or RPC_S_CALL_FAILED
                or RPC_E_DISCONNECTED
                or RPC_E_SERVERFAULT;
        }

        private void HandleComFailure(Exception ex, string context)
        {
            if (ex is InvalidComObjectException || (ex is COMException comEx && IsComDisconnected(comEx)))
            {
                if (!IsiTunesRunning(out _))
                {
                    DisconnectiTunes(wasAlive: true);
                }
                else
                {
                    Logger.Warn(TAG, ex, context);
                }
            }
            else if (ex is COMException)
            {
                // Transient COM error (e.g. RPC_E_CALL_REJECTED while iTunes is busy or showing a modal dialog)
                Logger.Debug(TAG, ex, context);
            }
            else
            {
                Logger.Error(TAG, ex, context);
            }
        }

        private void InitializeiTunesController()
        {
            _isStopped = false;

            _delayStartTimer?.Dispose();
            _delayStartTimer = new Timer()
            {
                AutoReset = false,
                Interval = 35000
            };

            _timelineTimer?.Stop();
            _timelineTimer = iTunesDispatcher.CreateTimer();
            _timelineTimer.Interval = TimeSpan.FromSeconds(1);
            _timelineTimer.Tick += (s, e) =>
            {
                try
                {
                    UpdateSMTCTimelineCore(_currentTrack);

                    if (!_isPlaying)
                    {
                        s.Stop();
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error updating iTunes timeline");
                }
            };
            _timelineTimer.IsRepeating = true;

            _statusTimer?.Dispose();
            _statusTimer = new Timer()
            {
                AutoReset = false,
                Interval = 1000
            };
            _statusTimer.Elapsed += (s, e) =>
            {
                if (_isStopped || Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    // Check if iTunes is currently running
                    if (IsiTunesRunning(out bool isResponsive))
                    {
                        if (!isResponsive)
                        {
                            Interlocked.Exchange(ref _isPolling, 0);
                            RestartStatusTimer();
                            return;
                        }

                        // Update SMTC display on iTunesDispatcher
                        // NOTE: Needed as the iTunes OnPlayerPlayEvent does not always fire
                        var enqueued = iTunesDispatcher.TryEnqueue(() =>
                        {
                            try
                            {
                                if (_isStopped)
                                {
                                    return;
                                }

                                // If running, check connection status
                                if (_iTunesApp == null && _delayStartTimer?.Enabled != true)
                                {
                                    InitializeiTunes();
                                    return;
                                }

                                if (_iTunesApp == null)
                                {
                                    return;
                                }

                                var playerState = _iTunesApp.PlayerState;
                                var iTrack = _iTunesApp.CurrentTrack;
                                var currentTrack = iTrack != null ? iTrack.GetMetadata() : null;

                                // If iTrack was non-null but GetMetadata failed (COM busy), skip this tick
                                if (iTrack != null && currentTrack == null)
                                {
                                    return;
                                }

                                var isPlaying = currentTrack != null && playerState == ITPlayerState.ITPlayerStatePlaying;

                                if (currentTrack == null)
                                {
                                    var hadTrack = !_metadataEmpty || _currentTrack != null;
                                    _isPlaying = false;
                                    _hasArtwork = false;
                                    _fallbackArtworkAttempted = false;
                                    _artworkRetryCount = 0;
                                    CancelFallbackArtwork();
                                    // Only update if track is N/A and metadata is populated
                                    if (!_metadataEmpty)
                                    {
                                        UpdateSMTCDisplay(null, null);
                                    }
                                    SetCurrentTrack(null);
                                    ClearRemoteStateSnapshot(notify: hadTrack);
                                }
                                else if (!IsSameTrack(_currentTrack, currentTrack))
                                {
                                    _isPlaying = isPlaying;
                                    _fallbackArtworkAttempted = false;
                                    _artworkRetryCount = 0;
                                    var artworkBytes = SaveArtwork(currentTrack, out _hasArtwork);
                                    UpdateSMTCDisplay(currentTrack, artworkBytes);

                                    if (_isPlaying && Settings.ShowTrackToast)
                                    {
                                        ShowToastNotification(currentTrack);
                                    }
                                    SetCurrentTrack(currentTrack);

                                    var remoteArtwork = _hasArtwork ? artworkBytes : null;
                                    var snapshot = UpdateRemoteStateSnapshot(currentTrack, isPlaying, remoteArtwork, updateArtwork: true);

                                    if (!_hasArtwork && !currentTrack.IsInLibrary)
                                    {
                                        QueueFallbackArtwork(currentTrack, deferTrackChanged: true);
                                    }
                                    else
                                    {
                                        CancelFallbackArtwork();
                                        NotifyTrackChanged(snapshot);
                                    }
                                }
                                else if (!_hasArtwork && _artworkRetryCount < 5 && currentTrack.Artwork != null)
                                {
                                    _artworkRetryCount++;
                                    var artworkBytes = SaveArtwork(currentTrack, out _hasArtwork);
                                    if (_hasArtwork)
                                    {
                                        CancelFallbackArtwork();
                                        _isPlaying = isPlaying;
                                        UpdateSMTCDisplay(currentTrack, artworkBytes);
                                        SetCurrentTrack(currentTrack);
                                        UpdateRemoteArtwork(artworkBytes);
                                    }
                                    else
                                    {
                                        currentTrack.Dispose();
                                    }
                                }
                                else if (_isPlaying != isPlaying)
                                {
                                    _isPlaying = isPlaying;
                                    UpdateSMTCPlaybackState(currentTrack);
                                    currentTrack.Dispose();

                                    var snapshot = UpdateRemoteStateSnapshot(_currentTrack, isPlaying);
                                    NotifyPlayerStateChanged(snapshot);
                                }
                                else
                                {
                                    // Same track and state; keep existing TrackMetadata and release duplicate COM artwork
                                    currentTrack.Dispose();
                                    CheckAndNotifyPlaylistModeChanges();
                                }

                                if (_isPlaying && _timelineTimer?.IsRunning != true)
                                {
                                    _timelineTimer?.Start();
                                }
                            }
                            catch (Exception ex)
                            {
                                HandleComFailure(ex, "Error polling iTunes status");
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _isPolling, 0);
                                RestartStatusTimer();
                            }
                        });

                        if (!enqueued)
                        {
                            Interlocked.Exchange(ref _isPolling, 0);
                        }
                    }
                    else
                    {
                        // Stop timer once process has ended
                        _delayStartTimer?.Stop();

                        if (_iTunesApp != null)
                        {
                            Interlocked.Exchange(ref _isPolling, 0);
                            DisconnectiTunes();
                        }
                        else
                        {
                            Interlocked.Exchange(ref _isPolling, 0);
                            RestartStatusTimer();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error in iTunes status timer");
                    Interlocked.Exchange(ref _isPolling, 0);
                    RestartStatusTimer();
                }
            };
            _statusTimer.Start();
        }

        private void InitializeiTunes()
        {
            try
            {
                Trace.WriteLine("Connecting to iTunes...");

                _iTunesApp = new iTunesAppClass();

                IntializeEvents();
                InitializeControls(_iTunesApp?.CurrentTrack?.GetMetadata());
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error connecting to iTunes");
            }
        }

        private string EnsureArtworkDirectory()
        {
            if (_artworkDirectory == null)
            {
#if UNPACKAGEDDEBUG || UNPACKAGEDRELEASE
                var basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                _artworkDirectory = Path.Combine(basePath, "iTunes.SMTC", "Artwork");
#else
                var baseFolder = Windows.Storage.ApplicationData.Current.LocalCacheFolder;
                _artworkDirectory = Path.Combine(baseFolder.Path, "Artwork");
#endif
                Directory.CreateDirectory(_artworkDirectory);
            }

            return _artworkDirectory;
        }

        private static string GetArtworkExtension(ITArtworkFormat format)
        {
            return format switch
            {
                ITArtworkFormat.ITArtworkFormatJPEG => ".jpg",
                ITArtworkFormat.ITArtworkFormatPNG => ".png",
                ITArtworkFormat.ITArtworkFormatBMP => ".bmp",
                _ => ".jpg",
            };
        }

        private void CleanupOldArtworkFiles(string directory, string keepFilePath)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "itunes_artwork_*"))
                {
                    if (!string.Equals(file, keepFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            File.Delete(file);
                        }
                        catch
                        {
                            // File may still be locked by an active toast notification; it will be cleaned up next time
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveArtworkBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return;
            }

            try
            {
                var artworkDir = EnsureArtworkDirectory();
                var ext = (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                    ? ".png"
                    : ".jpg";
                var filePath = Path.Combine(artworkDir, $"itunes_artwork_{Guid.NewGuid():N}{ext}");
                File.WriteAllBytes(filePath, bytes);
                _artworkUri = new Uri(filePath);
                CleanupOldArtworkFiles(artworkDir, filePath);
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, "Error writing online iTunes artwork to disk");
            }
        }

        private byte[] SaveArtwork(TrackMetadata track, out bool hasTrackArtwork)
        {
            hasTrackArtwork = false;
            string artworkDir;

            try
            {
                artworkDir = EnsureArtworkDirectory();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error initializing iTunes artwork directory");
                return null;
            }

            try
            {
                if (track?.Artwork != null)
                {
                    var ext = GetArtworkExtension(track.Artwork.Format);
                    var filePath = Path.Combine(artworkDir, $"itunes_artwork_{Guid.NewGuid():N}{ext}");

                    // Save artwork to a unique file so iTunes never collides with locked SMTC/toast files
                    track.Artwork.SaveArtworkToFile(filePath);

                    if (File.Exists(filePath))
                    {
                        var bytes = File.ReadAllBytes(filePath);
                        if (bytes.Length > 0)
                        {
                            _artworkUri = new Uri(filePath);
                            hasTrackArtwork = true;
                            CleanupOldArtworkFiles(artworkDir, filePath);
                            return bytes;
                        }
                    }
                }
                else if (track != null && !track.IsInLibrary &&
                         iTunesArtworkLookup.TryGetCachedArtwork(track.Artist, track.Album, track.Name, out var cachedBytes) &&
                         cachedBytes?.Length > 0)
                {
                    SaveArtworkBytes(cachedBytes);
                    hasTrackArtwork = true;
                    return cachedBytes;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error saving iTunes artwork");
            }

            // Fallback to placeholder artwork
            try
            {
                var fallbackPath = Path.Combine(artworkDir, "itunes_no_artwork.jpg");
                var fallbackBytes = Properties.Resources.no_artwork.ToBytes();
                if (!File.Exists(fallbackPath))
                {
                    File.WriteAllBytes(fallbackPath, fallbackBytes);
                }
                _artworkUri = new Uri(fallbackPath);
                CleanupOldArtworkFiles(artworkDir, null);
                return fallbackBytes;
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error saving fallback iTunes artwork");
                return null;
            }
        }

        public override void OnSystemControlsButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    switch (args.Button)
                    {
                        case SystemMediaTransportControlsButton.Play:
                            _iTunesApp?.PlayOrResume();
                            break;
                        case SystemMediaTransportControlsButton.Pause:
                            _iTunesApp?.PauseOrResume();
                            break;
                        case SystemMediaTransportControlsButton.Stop:
                            _iTunesApp?.Stop();
                            break;
                        case SystemMediaTransportControlsButton.Previous:
                            _iTunesApp?.BackTrack();
                            break;
                        case SystemMediaTransportControlsButton.Next:
                            _iTunesApp?.NextTrack();
                            break;
                        case SystemMediaTransportControlsButton.Rewind:
                            _iTunesApp?.Rewind();
                            break;
                        case SystemMediaTransportControlsButton.FastForward:
                            _iTunesApp?.FastForward();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error handling iTunes media button");
                }
            });
        }

        public override void OnSystemControlsShuffleEnabledChangeRequested(SystemMediaTransportControls sender, ShuffleEnabledChangeRequestedEventArgs args)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_iTunesApp != null)
                    {
                        var currentPlaylist = _iTunesApp.CurrentPlaylist;

                        if (currentPlaylist != null && _iTunesApp.CanSetShuffle[currentPlaylist])
                        {
                            currentPlaylist.Shuffle = args.RequestedShuffleEnabled;
                            sender.ShuffleEnabled = args.RequestedShuffleEnabled;
                            _lastShuffleEnabled = args.RequestedShuffleEnabled;

                            var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                            NotifyPlayerStateChanged(snapshot);
                        }
                        else
                        {
                            sender.ShuffleEnabled = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error changing iTunes shuffle state");
                }
            });
        }

        public override void OnSystemControlsAutoRepeatModeChangeRequested(SystemMediaTransportControls sender, AutoRepeatModeChangeRequestedEventArgs args)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_iTunesApp != null)
                    {
                        var currentPlaylist = _iTunesApp.CurrentPlaylist;

                        if (currentPlaylist != null && _iTunesApp.CanSetSongRepeat[currentPlaylist])
                        {
                            switch (args.RequestedAutoRepeatMode)
                            {
                                case MediaPlaybackAutoRepeatMode.None:
                                    currentPlaylist.SongRepeat = ITPlaylistRepeatMode.ITPlaylistRepeatModeOff;
                                    break;
                                case MediaPlaybackAutoRepeatMode.Track:
                                    currentPlaylist.SongRepeat = ITPlaylistRepeatMode.ITPlaylistRepeatModeOne;
                                    break;
                                case MediaPlaybackAutoRepeatMode.List:
                                    currentPlaylist.SongRepeat = ITPlaylistRepeatMode.ITPlaylistRepeatModeAll;
                                    break;
                            }

                            sender.AutoRepeatMode = args.RequestedAutoRepeatMode;
                            _lastRepeatMode = args.RequestedAutoRepeatMode;

                            var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                            NotifyPlayerStateChanged(snapshot);
                        }
                        else
                        {
                            sender.AutoRepeatMode = MediaPlaybackAutoRepeatMode.None;
                        }
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error changing iTunes repeat mode");
                }
            });
        }

        public override void OnSystemControlsPlaybackPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_iTunesApp != null)
                    {
                        var pos = (int)args.RequestedPlaybackPosition.TotalSeconds;
                        _iTunesApp.PlayerPosition = pos;
                        UpdateRemotePlaybackPosition(pos, notify: true);
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error changing iTunes playback position");
                }
            });
        }

        private void IntializeEvents()
        {
            if (_iTunesApp != null)
            {
                _iTunesApp.OnPlayerPlayingTrackChangedEvent += _iTunesApp_OnPlayerPlayingTrackChangedEvent;
                _iTunesApp.OnPlayerPlayEvent += _iTunesApp_OnPlayerPlayEvent;
                _iTunesApp.OnPlayerStopEvent += _iTunesApp_OnPlayerStopEvent;
                _iTunesApp.OnQuittingEvent += _iTunesApp_OnQuittingEvent;
                _iTunesApp.OnAboutToPromptUserToQuitEvent += _iTunesApp_OnAboutToPromptUserToQuitEvent;
            }
        }

        private void RemoveEvents()
        {
            var app = _iTunesApp;
            if (app != null)
            {
                try
                {
                    app.OnPlayerPlayingTrackChangedEvent -= _iTunesApp_OnPlayerPlayingTrackChangedEvent;
                    app.OnPlayerPlayEvent -= _iTunesApp_OnPlayerPlayEvent;
                    app.OnPlayerStopEvent -= _iTunesApp_OnPlayerStopEvent;
                    app.OnQuittingEvent -= _iTunesApp_OnQuittingEvent;
                    app.OnAboutToPromptUserToQuitEvent -= _iTunesApp_OnAboutToPromptUserToQuitEvent;
                }
                catch (Exception)
                {
                    // Ignore. iTunes may be in the process of ending
                }
            }
        }

        private void _iTunesApp_OnAboutToPromptUserToQuitEvent()
        {
            try
            {
                // Disconnect before user is prompted, to avoid 'scripting' popup
                DisconnectiTunes(wasAlive: true);
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error handling iTunes prompt-to-quit event");
            }
        }

        private void _iTunesApp_OnQuittingEvent()
        {
            try
            {
                DisconnectiTunes(wasAlive: true);
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error handling iTunes quitting event");
            }
        }

        private void DisconnectiTunes(bool wasAlive = false, bool stop = false)
        {
            bool scheduleReconnect = false;

            lock (_disconnectLock)
            {
                Trace.WriteLine("Disconnecting...");

                try
                {
                    _statusTimer?.Stop();
                    _timelineTimer?.Stop();
                    _delayStartTimer?.Stop();
                }
                catch { }

                SetCurrentTrack(null);

                if (_iTunesApp != null)
                {
                    Trace.WriteLine("Releasing iTunes COM object...");
                    wasAlive = true;

                    RemoveEvents();

                    try
                    {
                        Marshal.FinalReleaseComObject(_iTunesApp);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(TAG, ex, "Error releasing iTunes COM object");
                    }

                    _iTunesApp = null;
                }

                GC.Collect();

                _isPlaying = false;
                _metadataEmpty = true;
                _hasArtwork = false;
                _fallbackArtworkAttempted = false;
                _artworkRetryCount = 0;
                _lastFlaUiArtworkBytes = null;
                CancelFallbackArtwork();
                ClearRemoteStateSnapshot(notify: wasAlive);

                try
                {
                    if (_systemMediaTransportControls != null)
                    {
                        _systemMediaTransportControls.IsEnabled = false;
                    }
                }
                catch { }

                scheduleReconnect = !stop && !_isStopped;
            }

            if (scheduleReconnect)
            {
                Task.Run(async () =>
                {
                    try
                    {
                        // Give process time to end
                        Trace.WriteLine("Starting disconnect delay...");
                        await Task.Delay(TimeSpan.FromSeconds(15));
                        Trace.WriteLine("Ended disconnect delay...");

                        if (_isStopped)
                        {
                            return;
                        }

                        if (wasAlive)
                        {
                            // NOTE: if the scripting popup appears, iTunes will close in 30s
                            // Therefore the process may still be alive after disconnecting
                            // To prevent restarting iTunes after disconnecting (since the process is still alive, delay the status timer
                            // from starting by waiting ~30s; We'll stop timer once time has expired or iTunes process ended
                            _delayStartTimer?.Start();
                        }

                        RestartStatusTimer();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error in iTunes disconnect delay");
                    }
                });
            }
        }

        private void InitializeControls(TrackMetadata currentTrack)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    _statusTimer?.Stop();

                    var playerState = _iTunesApp?.PlayerState ?? ITPlayerState.ITPlayerStateStopped;

                    _isPlaying = currentTrack != null && playerState == ITPlayerState.ITPlayerStatePlaying;
                    _fallbackArtworkAttempted = false;
                    _artworkRetryCount = 0;

                    var artworkBytes = SaveArtwork(currentTrack, out _hasArtwork);
                    UpdateSMTCDisplay(currentTrack, artworkBytes);
                    UpdateSMTCTimelineCore(currentTrack);

                    SetCurrentTrack(currentTrack);

                    var remoteArtwork = _hasArtwork ? artworkBytes : null;
                    var snapshot = UpdateRemoteStateSnapshot(currentTrack, _isPlaying, remoteArtwork, updateArtwork: true);

                    if (currentTrack != null && !_hasArtwork && !currentTrack.IsInLibrary)
                    {
                        QueueFallbackArtwork(currentTrack, deferTrackChanged: true);
                    }
                    else
                    {
                        CancelFallbackArtwork();
                        NotifyTrackChanged(snapshot);
                    }

                    if (_isPlaying)
                    {
                        _timelineTimer?.Start();
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error initializing iTunes controls");
                }
                finally
                {
                    RestartStatusTimer();
                }
            });
        }

        private void _iTunesApp_OnPlayerStopEvent(object iTrack)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    _statusTimer?.Stop();
                    _timelineTimer?.Stop();

                    var isPlaying = false;

                    var track = GetCurrentTrack(iTrack)?.GetMetadata();

                    if (!IsSameTrack(_currentTrack, track))
                    {
                        _isPlaying = isPlaying;
                        _fallbackArtworkAttempted = false;
                        _artworkRetryCount = 0;
                        var artworkBytes = SaveArtwork(track, out _hasArtwork);
                        UpdateSMTCDisplay(track, artworkBytes);
                        SetCurrentTrack(track);

                        var remoteArtwork = _hasArtwork ? artworkBytes : null;
                        var snapshot = UpdateRemoteStateSnapshot(track, isPlaying, remoteArtwork, updateArtwork: true);

                        if (track != null && !_hasArtwork && !track.IsInLibrary)
                        {
                            QueueFallbackArtwork(track, deferTrackChanged: true);
                        }
                        else
                        {
                            CancelFallbackArtwork();
                            NotifyTrackChanged(snapshot);
                        }
                    }
                    else if (_isPlaying != isPlaying)
                    {
                        _isPlaying = isPlaying;
                        UpdateSMTCPlaybackState(track);
                        track?.Dispose();

                        var snapshot = UpdateRemoteStateSnapshot(_currentTrack, isPlaying);
                        NotifyPlayerStateChanged(snapshot);
                    }
                    else
                    {
                        track?.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error handling iTunes player stop event");
                }
                finally
                {
                    RestartStatusTimer();
                }
            });
        }

        private void _iTunesApp_OnPlayerPlayEvent(object iTrack)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    _statusTimer?.Stop();
                    _timelineTimer?.Stop();

                    var isPlaying = true;

                    var track = GetCurrentTrack(iTrack)?.GetMetadata();

                    if (!IsSameTrack(_currentTrack, track))
                    {
                        _isPlaying = isPlaying;
                        _fallbackArtworkAttempted = false;
                        _artworkRetryCount = 0;
                        var artworkBytes = SaveArtwork(track, out _hasArtwork);
                        UpdateSMTCDisplay(track, artworkBytes);
                        SetCurrentTrack(track);

                        var remoteArtwork = _hasArtwork ? artworkBytes : null;
                        var snapshot = UpdateRemoteStateSnapshot(track, isPlaying, remoteArtwork, updateArtwork: true);

                        if (track != null && !_hasArtwork && !track.IsInLibrary)
                        {
                            QueueFallbackArtwork(track, deferTrackChanged: true);
                        }
                        else
                        {
                            CancelFallbackArtwork();
                            NotifyTrackChanged(snapshot);
                        }

                        if (Settings.ShowTrackToast)
                        {
                            ShowToastNotification(_currentTrack);
                        }
                    }
                    else if (!_hasArtwork && track?.Artwork != null)
                    {
                        _isPlaying = isPlaying;
                        var artworkBytes = SaveArtwork(track, out _hasArtwork);
                        if (_hasArtwork)
                        {
                            CancelFallbackArtwork();
                        }
                        UpdateSMTCDisplay(track, artworkBytes);
                        SetCurrentTrack(track);
                        UpdateRemoteArtwork(artworkBytes);
                    }
                    else if (_isPlaying != isPlaying)
                    {
                        _isPlaying = isPlaying;
                        UpdateSMTCPlaybackState(track);
                        track?.Dispose();

                        var snapshot = UpdateRemoteStateSnapshot(_currentTrack, isPlaying);
                        NotifyPlayerStateChanged(snapshot);

                        if (Settings.ShowTrackToast)
                        {
                            ShowToastNotification(_currentTrack);
                        }
                    }
                    else
                    {
                        track?.Dispose();
                    }

                    _timelineTimer?.Start();
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error handling iTunes player play event");
                }
                finally
                {
                    RestartStatusTimer();
                }
            });
        }

        private void _iTunesApp_OnPlayerPlayingTrackChangedEvent(object iTrack)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    _statusTimer?.Stop();

                    var currentTrack = GetCurrentTrack(iTrack)?.GetMetadata();
                    if (IsSameTrack(_currentTrack, currentTrack) && (_hasArtwork || _fallbackArtworkAttempted))
                    {
                        currentTrack?.Dispose();
                        return;
                    }

                    _fallbackArtworkAttempted = false;
                    _artworkRetryCount = 0;
                    var artworkBytes = currentTrack != null ? SaveArtwork(currentTrack, out _hasArtwork) : null;
                    if (currentTrack == null)
                    {
                        _hasArtwork = false;
                    }
                    UpdateSMTCDisplay(currentTrack, artworkBytes);
                    SetCurrentTrack(currentTrack);

                    var remoteArtwork = _hasArtwork ? artworkBytes : null;
                    var snapshot = UpdateRemoteStateSnapshot(currentTrack, _isPlaying, remoteArtwork, updateArtwork: true);

                    if (currentTrack != null && !_hasArtwork && !currentTrack.IsInLibrary)
                    {
                        QueueFallbackArtwork(currentTrack, deferTrackChanged: true);
                    }
                    else
                    {
                        CancelFallbackArtwork();
                        NotifyTrackChanged(snapshot);
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error handling iTunes playing track changed event");
                }
                finally
                {
                    RestartStatusTimer();
                }
            });
        }

        private IITTrack GetCurrentTrack(object iTrack)
        {
            IITTrack currentTrack;

            if (iTrack is IITTrack track)
            {
                currentTrack = track;
            }
            else
            {
                currentTrack = _iTunesApp?.CurrentTrack;
            }

            return currentTrack;
        }

        private void UpdateSMTCDisplay(TrackMetadata currentTrack, byte[] artworkBytes)
        {
            var updateId = Interlocked.Increment(ref _smtcUpdateId);

            iTunesDispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (updateId != _smtcUpdateId)
                    {
                        return;
                    }

                    // Prepare thumbnail in memory BEFORE touching DisplayUpdater so ClearAll() and Update()
                    // execute atomically with no await in between and no file-locking races with SMTC.
                    RandomAccessStreamReference thumbnail = null;
                    if (currentTrack != null && artworkBytes != null && artworkBytes.Length > 0)
                    {
                        try
                        {
                            using var memStream = new MemoryStream(artworkBytes, writable: false);
                            var ras = await memStream.CopyToRandomAccessStream();
                            thumbnail = RandomAccessStreamReference.CreateFromStream(ras);
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(TAG, ex, "Error creating iTunes artwork stream");
                        }
                    }

                    if (updateId != _smtcUpdateId)
                    {
                        return;
                    }

                    var playerState = _iTunesApp?.PlayerState ?? ITPlayerState.ITPlayerStateStopped;

                    switch (playerState)
                    {
                        case ITPlayerState.ITPlayerStateStopped:
                            _systemMediaTransportControls.PlaybackStatus = currentTrack != null ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Stopped;
                            break;
                        case ITPlayerState.ITPlayerStatePlaying:
                            _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Playing;
                            break;
                        case ITPlayerState.ITPlayerStateFastForward:
                        case ITPlayerState.ITPlayerStateRewind:
                            _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Paused;
                            break;
                    }

                    _systemMediaTransportControls.IsEnabled = currentTrack != null;

                    try
                    {
                        var playlist = _iTunesApp?.CurrentPlaylist;
                        _systemMediaTransportControls.ShuffleEnabled = playlist?.Shuffle ?? false;
                        _systemMediaTransportControls.AutoRepeatMode = GetRepeatModeFromITunes(playlist?.SongRepeat) ?? MediaPlaybackAutoRepeatMode.None;
                    }
                    catch
                    {
                        // CurrentPlaylist may be unavailable when iTunes is busy or switching sources
                    }

                    SystemMediaTransportControlsDisplayUpdater updater = _systemMediaTransportControls.DisplayUpdater;
                    updater.ClearAll();

                    if (currentTrack != null)
                    {
                        updater.Type = MediaPlaybackType.Music;
                        updater.AppMediaId = currentTrack.DatabaseID.ToString();
                        updater.MusicProperties.Artist = currentTrack.Artist;
                        updater.MusicProperties.AlbumTitle = currentTrack.Album;
                        updater.MusicProperties.Title = currentTrack.Name;
                        updater.MusicProperties.TrackNumber = currentTrack.TrackNumber;
                        updater.Thumbnail = thumbnail;

                        _metadataEmpty = false;
                    }
                    else
                    {
                        _metadataEmpty = true;
                    }

                    updater.Update();
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error updating iTunes SMTC display");
                }
            });
        }

        private void UpdateSMTCPlaybackState(TrackMetadata currentTrack)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    var playerState = _iTunesApp?.PlayerState ?? ITPlayerState.ITPlayerStateStopped;

                    switch (playerState)
                    {
                        case ITPlayerState.ITPlayerStateStopped:
                            _systemMediaTransportControls.PlaybackStatus = currentTrack != null ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Stopped;
                            break;
                        case ITPlayerState.ITPlayerStatePlaying:
                            _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Playing;
                            break;
                        case ITPlayerState.ITPlayerStateFastForward:
                        case ITPlayerState.ITPlayerStateRewind:
                            _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Paused;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error updating iTunes SMTC playback state");
                }
            });
        }

        private void UpdateSMTCTimelineCore(TrackMetadata currentTrack)
        {
            // Update timeline
            var timelineProperties = new SystemMediaTransportControlsTimelineProperties();

            if (currentTrack != null && _iTunesApp != null)
            {
                var pos = Math.Max(0, _iTunesApp.PlayerPosition);
                var prevPos = _lastPlayerPosition;
                bool jumped = prevPos >= 0 && Math.Abs(pos - prevPos) > 3;
                UpdateRemotePlaybackPosition(pos, notify: jumped);

                timelineProperties.StartTime = TimeSpan.FromSeconds(currentTrack.StartTime);
                timelineProperties.EndTime = TimeSpan.FromSeconds(currentTrack.EndTime);
                timelineProperties.Position = TimeSpan.FromSeconds(pos);

                timelineProperties.MinSeekTime = TimeSpan.FromSeconds(currentTrack.StartTime);
                timelineProperties.MaxSeekTime = TimeSpan.FromSeconds(currentTrack.EndTime);
            }

            _systemMediaTransportControls.UpdateTimelineProperties(timelineProperties);
        }

        private static MediaPlaybackAutoRepeatMode? GetRepeatModeFromITunes(ITPlaylistRepeatMode? repeatMode)
        {
            return repeatMode switch
            {
                ITPlaylistRepeatMode.ITPlaylistRepeatModeOff => MediaPlaybackAutoRepeatMode.None,
                ITPlaylistRepeatMode.ITPlaylistRepeatModeOne => MediaPlaybackAutoRepeatMode.Track,
                ITPlaylistRepeatMode.ITPlaylistRepeatModeAll => MediaPlaybackAutoRepeatMode.List,
                _ => null,
            };
        }

        private static bool IsiTunesRunning(out bool isResponsive)
        {
            Process[] iTunesProcesses = Process.GetProcessesByName("iTunes");
            isResponsive = false;

            try
            {
                if (iTunesProcesses.Length == 0)
                {
                    return false;
                }

                foreach (var p in iTunesProcesses)
                {
                    try
                    {
                        var hwnd = p.MainWindowHandle;
                        if (hwnd == IntPtr.Zero || AMWindow.IsWindowResponsive(hwnd))
                        {
                            isResponsive = true;
                            break;
                        }
                    }
                    catch
                    {
                        // Process may have exited
                    }
                }

                return true;
            }
            finally
            {
                foreach (var p in iTunesProcesses)
                {
                    p.Dispose();
                }
            }
        }

        private void ResetToken()
        {
            var old = Interlocked.Exchange(ref cts, new CancellationTokenSource());
            try
            {
                old?.Cancel();
                old?.Dispose();
            }
            catch { }
        }

        private void ShowToastNotification(TrackMetadata track)
        {
            if (track != null)
            {
                ResetToken();
                var token = cts.Token;
                var artworkUri = _artworkUri;

                iTunesDispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        if (token.IsCancellationRequested) return;

                        var notifTag = GetNotificationTag();

                        try
                        {
                            ToastNotificationManagerCompat.History.Remove(notifTag);
                        }
                        catch { }

                        var builder = new ToastContentBuilder()
                            .AddText(track.Name, AdaptiveTextStyle.Base, hintMaxLines: 1)
                            .AddText(track.Artist, AdaptiveTextStyle.Body, hintMaxLines: 1)
                            .AddText(track.Album, AdaptiveTextStyle.Body, hintMaxLines: 1)
                            .AddAudio(null, silent: true); // Disable sound

                        if (artworkUri != null)
                        {
                            builder.AddAppLogoOverride(artworkUri);
                        }

                        builder.Show(async (t) =>
                        {
                            t.ExpirationTime = DateTimeOffset.Now.AddSeconds(5);
                            t.Tag = notifTag;

                            try
                            {
                                await Task.Delay(5250, token);

                                ToastNotificationManagerCompat.History.Remove(t.Tag);
                            }
                            catch { }
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error showing iTunes toast notification");
                    }
                });
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Dispose managed state (managed objects)
                Destroy();

                _ = iTunesDispatcherCtrl.ShutdownQueueAsync();

                _delayStartTimer?.Stop();
                _statusTimer?.Stop();

                _delayStartTimer?.Dispose();
                _statusTimer?.Dispose();
                _flaUiArtwork.Dispose();

                SetCurrentTrack(null);
            }

            // Free unmanaged resources (unmanaged objects) and override finalizer
            if (_iTunesApp != null)
            {
                try
                {
                    Marshal.FinalReleaseComObject(_iTunesApp);
                }
                catch { }
            }
            // Set large fields to null
            _iTunesApp = null;

            base.Dispose(disposing);
        }

        // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
        ~iTunesController()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: false);
        }
    }
}
