using AMWindow = iTunes.SMTC.AppleMusic.Model.AMWindow;
using iTunes.SMTC.iTunes.Extensions;
using iTunes.SMTC.iTunes.Model;
using iTunes.SMTC.Logging;
using iTunesLib;
using Microsoft.Toolkit.Uwp.Notifications;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Timer = System.Timers.Timer;

namespace iTunes.SMTC.iTunes
{
    public class iTunesController : BaseController
    {
        private const string TAG = nameof(iTunesController);

        private const int RPC_S_SERVER_UNAVAILABLE = unchecked((int)0x800706BA);
        private const int RPC_S_CALL_FAILED = unchecked((int)0x800706BE);
        private const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
        private const int RPC_E_SERVERFAULT = unchecked((int)0x80010105);

        private readonly object _disconnectLock = new();

        private bool _isPlaying = false;
        private bool _metadataEmpty = true;
        private volatile bool _isStopped = true;
        private int _isPolling = 0;

        private iTunesApp _iTunesApp;
        private TrackMetadata _currentTrack;
        private readonly DispatcherQueueController iTunesDispatcherCtrl;
        private readonly DispatcherQueue iTunesDispatcher;

        private DispatcherQueueTimer _timelineTimer;
        private Timer _statusTimer;
        private Timer _delayStartTimer;

        private Uri _artworkUri;

        private CancellationTokenSource cts = null;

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
                                    _isPlaying = false;
                                    // Only update if track is N/A and metadata is populated
                                    if (!_metadataEmpty)
                                    {
                                        UpdateSMTCDisplay(null);
                                    }
                                    SetCurrentTrack(null);
                                }
                                else if (_currentTrack == null || _currentTrack.DatabaseID != currentTrack.DatabaseID)
                                {
                                    _isPlaying = isPlaying;
                                    SaveArtwork(currentTrack);
                                    UpdateSMTCDisplay(currentTrack);

                                    if (_isPlaying && Settings.ShowTrackToast)
                                    {
                                        ShowToastNotification(currentTrack);
                                    }
                                    SetCurrentTrack(currentTrack);
                                }
                                else if (_isPlaying != isPlaying)
                                {
                                    _isPlaying = isPlaying;
                                    UpdateSMTCPlaybackState(currentTrack);
                                    currentTrack.Dispose();
                                }
                                else
                                {
                                    // Same track and state; keep existing TrackMetadata and release duplicate COM artwork
                                    currentTrack.Dispose();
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
                SentrySdk.CaptureException(ex);
            }
        }

        private void SaveArtwork(TrackMetadata track)
        {
            if (_artworkUri == null)
            {
                try
                {
#if UNPACKAGEDDEBUG || UNPACKAGEDRELEASE
                    var BasePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                    var AppPath = Path.Combine(BasePath, "iTunes.SMTC");
                    Directory.CreateDirectory(AppPath);
                    var FilePath = Path.Combine(AppPath, "artwork.img");
                    _artworkUri = new Uri(FilePath);
#else
                    var BaseFolder = ApplicationData.Current.LocalCacheFolder;
                    var ArtworkFolderPath = Path.Combine(BaseFolder.Path, "Artwork");
                    Directory.CreateDirectory(ArtworkFolderPath);
                    var ArtworkFilePath = Path.Combine(ArtworkFolderPath, "artwork.img");
                    _artworkUri = new Uri(ArtworkFilePath);
#endif
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error initializing iTunes artwork path");
                    return;
                }
            }

            try
            {
                if (track?.Artwork != null)
                {
                    // Save artwork to file
                    track.Artwork.SaveArtworkToFile(_artworkUri.LocalPath);
                    return;
                }

                // Delete artwork or replace with empty
                Properties.Resources.no_artwork.Save(_artworkUri.LocalPath);
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error saving iTunes artwork");
                SentrySdk.CaptureException(ex);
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
                        _iTunesApp.PlayerPosition = (int)args.RequestedPlaybackPosition.TotalSeconds;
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

                    SaveArtwork(currentTrack);
                    UpdateSMTCDisplay(currentTrack);
                    UpdateSMTCTimelineCore(currentTrack);

                    SetCurrentTrack(currentTrack);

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

                    if (_currentTrack == null || _currentTrack.DatabaseID != track?.DatabaseID)
                    {
                        _isPlaying = isPlaying;
                        SaveArtwork(track);
                        UpdateSMTCDisplay(track);
                        SetCurrentTrack(track);
                    }
                    else if (_isPlaying != isPlaying)
                    {
                        _isPlaying = isPlaying;
                        UpdateSMTCPlaybackState(track);
                        track?.Dispose();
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

                    if (_currentTrack == null || _currentTrack.DatabaseID != track?.DatabaseID)
                    {
                        _isPlaying = isPlaying;
                        SaveArtwork(track);
                        UpdateSMTCDisplay(track);
                        SetCurrentTrack(track);
                    }
                    else if (_isPlaying != isPlaying)
                    {
                        _isPlaying = isPlaying;
                        UpdateSMTCPlaybackState(track);
                        track?.Dispose();
                    }
                    else
                    {
                        track?.Dispose();
                    }

                    if (Settings.ShowTrackToast)
                    {
                        ShowToastNotification(_currentTrack);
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
                    if (currentTrack != null)
                    {
                        SaveArtwork(currentTrack);
                    }
                    UpdateSMTCDisplay(currentTrack);
                    SetCurrentTrack(currentTrack);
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

        private void UpdateSMTCDisplay(TrackMetadata currentTrack)
        {
            iTunesDispatcher.TryEnqueue(async () =>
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

                        if (_artworkUri != null)
                        {
                            try
                            {
                                updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(_artworkUri.LocalPath));
                            }
                            catch (Exception ex)
                            {
                                Logger.Error(TAG, ex, "Error loading iTunes artwork thumbnail");
                                SentrySdk.CaptureException(ex);
                            }
                        }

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
                timelineProperties.StartTime = TimeSpan.FromSeconds(currentTrack.StartTime);
                timelineProperties.EndTime = TimeSpan.FromSeconds(currentTrack.EndTime);
                timelineProperties.Position = TimeSpan.FromSeconds(_iTunesApp.PlayerPosition);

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

                        if (_artworkUri != null)
                        {
                            builder.AddAppLogoOverride(_artworkUri);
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
