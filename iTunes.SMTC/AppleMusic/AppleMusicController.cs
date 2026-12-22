using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Remote;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using Microsoft.Toolkit.Uwp.Notifications;
using System.Diagnostics;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Timer = System.Timers.Timer;

namespace iTunes.SMTC.AppleMusic
{
    public partial class AppleMusicController : BaseController, IRemoteMediaSession
    {
        private const string TAG = nameof(AppleMusicController);

        private bool _isPlaying = false;
        private bool _metadataEmpty = true;
        private TrackMetadata _currentTrack;

        private readonly DispatcherQueueController ArtworkDispatcherCtrl;
        private readonly DispatcherQueue ArtworkDispatcher;

        private Timer _statusTimer;
        private volatile bool _isControllerStopped = true;
        private int _isUpdatingStatus = 0;

        public override string Key => "AMPreview";
        public string DisplayName => "Apple Music";
        public override bool IsEnabled => Settings.EnableAppleMusicController;
        public bool IsActive => IsInitialized && (_isPlaying || !_metadataEmpty || _currentTrack != null);
        public bool IsPlaying => _isPlaying;

        private Uri _artworkUri;
        private string _artworkDirectory;

        private CancellationTokenSource toastCts = null;
        private CancellationTokenSource artworkCts = null;

        private Task _currentArtworkSaveOperation = null;

        public AppleMusicController() : base()
        {
            ArtworkDispatcherCtrl = DispatcherQueueController.CreateOnDedicatedThread();
            ArtworkDispatcher = ArtworkDispatcherCtrl.DispatcherQueue;
        }

        protected override string GetNotificationTag() => "AMPreview.SMTC";

        public override void Initialize()
        {
            InitializeAMController();
            base.Initialize();
        }

        public override void Destroy()
        {
            _isControllerStopped = true;
            _statusTimer?.Stop();
            StopNPSMService();
            StopFlaUI();

            _isPlaying = false;
            _metadataEmpty = true;
            _currentTrack = null;

            if (_systemMediaTransportControls != null)
            {
                _systemMediaTransportControls.IsEnabled = false;
            }

            base.Destroy();
        }

        private void InitializeAMController()
        {
            _isControllerStopped = false;
            _statusTimer?.Dispose();
            _statusTimer = new Timer()
            {
                AutoReset = false,
                Interval = 1000
            };
            _statusTimer.Elapsed += (s, e) =>
            {
                if (_isControllerStopped || Interlocked.CompareExchange(ref _isUpdatingStatus, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    // Check if Apple Music is currently running
                    if (IsAppleMusicRunning())
                    {
                        var playerInfo = GetAMPlayerInfo(skipIfBusy: true);

                        if (playerInfo != null)
                        {
                            // Update SMTC display
                            UpdateSMTCDisplay(playerInfo);

                            if (UseMediaSession)
                            {
                                UpdateSMTCExtras(playerInfo);
                            }
                        }
                        else if (UseMediaSession)
                        {
                            UpdateSMTCExtras(null);
                        }
                        else
                        {
                            UpdateSMTCDisplay(null);
                        }
                    }
                    else
                    {
                        // clear info
                        //_currentTrack?.Dispose();
                        _currentTrack = null;

                        if (_systemMediaTransportControls?.DisplayUpdater?.Type != MediaPlaybackType.Unknown)
                        {
                            UpdateSMTCDisplay(null);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error updating status");
                }
                finally
                {
                    Interlocked.Exchange(ref _isUpdatingStatus, 0);

                    if (!_isControllerStopped)
                    {
                        try
                        {
                            _statusTimer?.Start();
                        }
                        catch { }
                    }
                }
            };

            StartNPSMService();

            if (!_isControllerStopped && !_statusTimer.Enabled)
            {
                _statusTimer.Start();
            }
        }

        private static bool IsAppleMusicRunning()
        {
            Process[] processes = Process.GetProcessesByName("AppleMusic");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var p in processes)
                {
                    p.Dispose();
                }
            }
        }

        private void ResetToastToken()
        {
            var old = Interlocked.Exchange(ref toastCts, new CancellationTokenSource());
            try
            {
                old?.Cancel();
                old?.Dispose();
            }
            catch { }
        }

        private void ResetArtworkToken()
        {
            var old = Interlocked.Exchange(ref artworkCts, new CancellationTokenSource());
            try
            {
                old?.Cancel();
                old?.Dispose();
            }
            catch { }
        }

        public override void OnSystemControlsAutoRepeatModeChangeRequested(SystemMediaTransportControls sender, AutoRepeatModeChangeRequestedEventArgs args)
        {
            SendMediaCommand(RemoteControlCommand.Repeat);
        }

        public override void OnSystemControlsButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play:
                case SystemMediaTransportControlsButton.Pause:
                case SystemMediaTransportControlsButton.Stop:
                    SendMediaCommand(RemoteControlCommand.PlayPauseStop);
                    break;
                case SystemMediaTransportControlsButton.Next:
                    SendMediaCommand(RemoteControlCommand.SkipForward);
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    SendMediaCommand(RemoteControlCommand.SkipBack);
                    break;
            }
        }

        public override void OnSystemControlsPlaybackPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
        {
            // Apple Music Preview doesn't support changing playback position natively as of now
            // Fallback to FlaUI
            UpdateAMPlayerPlaybackPosition(args.RequestedPlaybackPosition);
        }

        public override void OnSystemControlsShuffleEnabledChangeRequested(SystemMediaTransportControls sender, ShuffleEnabledChangeRequestedEventArgs args)
        {
            SendMediaCommand(RemoteControlCommand.Shuffle);
        }

        public Task<PlayerStateModel> GetPlayerStateAsync(bool includeArtwork = false) => GetPlayerState(includeArtwork);

        public Task<byte[]> GetArtworkAsync() => GetArtwork();

        public void SendCommand(RemoteControlCommand command) => SendMediaCommand(command);

        public void SetPlaybackPosition(double timeInSeconds) => UpdateAMPlayerPlaybackPosition(timeInSeconds);

        internal void SendMediaCommand(RemoteControlCommand command)
        {
            try
            {
                switch (command)
                {
                    case RemoteControlCommand.SkipBack:
                        if (MediaPlaybackSource != null && _npsmInfo?.IsPreviousEnabled == true)
                        {
                            MediaPlaybackSource?.SendMediaPlaybackCommand(NPSMLib.MediaPlaybackCommands.Previous);
                        }
                        else
                        {
                            SendAMPlayerCommand(command);

                            if (PlayerStateChanged?.HasListeners() == true)
                            {
                                PlayerStateChanged?.Invoke(this, GetAMPlayerInfo()?.ToPlayerStateModel() ?? _npsmInfo?.ToPlayerStateModel());
                            }
                        }
                        break;
                    case RemoteControlCommand.PlayPauseStop:
                        if (MediaPlaybackSource != null && _npsmInfo?.IsPlayEnabled == true)
                        {
                            MediaPlaybackSource?.SendMediaPlaybackCommand(NPSMLib.MediaPlaybackCommands.Play);
                        }
                        else if (MediaPlaybackSource != null && _npsmInfo?.IsPauseEnabled == true)
                        {
                            MediaPlaybackSource?.SendMediaPlaybackCommand(NPSMLib.MediaPlaybackCommands.Pause);
                        }
                        else if (MediaPlaybackSource != null && _npsmInfo?.IsStopEnabled == true)
                        {
                            MediaPlaybackSource?.SendMediaPlaybackCommand(NPSMLib.MediaPlaybackCommands.Stop);
                        }
                        else
                        {
                            SendAMPlayerCommand(command);
                        }
                        break;
                    case RemoteControlCommand.SkipForward:
                        if (MediaPlaybackSource != null && _npsmInfo?.IsNextEnabled == true)
                        {
                            MediaPlaybackSource?.SendMediaPlaybackCommand(NPSMLib.MediaPlaybackCommands.Next);
                        }
                        else
                        {
                            SendAMPlayerCommand(command);
                        }
                        break;
                    // Apple Music Preview doesn't support changing repeat or shuffle mode as of now
                    // Fallback to FlaUI
                    case RemoteControlCommand.Shuffle:
                    case RemoteControlCommand.Repeat:
                        SendAMPlayerCommand(command);

                        if (PlayerStateChanged?.HasListeners() == true)
                        {
                            PlayerStateChanged?.Invoke(this, GetAMPlayerInfo()?.ToPlayerStateModel() ?? _npsmInfo?.ToPlayerStateModel());
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error sending media command");
            }
        }

        internal async Task<PlayerStateModel> GetPlayerState(bool includeArtwork = false)
        {
            if (GetAMPlayerInfo() is AMPlayerInfo playerInfo && playerInfo?.TrackData != null)
            {
                if (includeArtwork)
                {
                    playerInfo.TrackData.Artwork = await GetArtwork();
                }
                return playerInfo.ToPlayerStateModel(includeArtwork);
            }
            else if (_npsmInfo?.TrackData != null)
            {
                if (includeArtwork && _npsmInfo.TrackData.Artwork == null)
                {
                    _npsmInfo.TrackData.Artwork = await GetArtwork();
                }
                return _npsmInfo.ToPlayerStateModel(includeArtwork);
            }
            else
            {
                return new PlayerStateModel()
                {
                    IsPlaying = false
                };
            }

            /*
            var player = GetMediaPlayer();

            if (player.SystemMediaTransportControls.PlaybackStatus == MediaPlaybackStatus.Playing || player.SystemMediaTransportControls.PlaybackStatus == MediaPlaybackStatus.Paused)
            {
                var musicProps = player.SystemMediaTransportControls.DisplayUpdater.MusicProperties;
                var artwork = includeArtwork ? await GetArtwork() : null;

                return new PlayerStateModel()
                {
                    IsPlaying = player.SystemMediaTransportControls.PlaybackStatus == MediaPlaybackStatus.Playing,
                    PlayPauseStopButtonState = player.SystemMediaTransportControls.PlaybackStatus == MediaPlaybackStatus.Playing ? PlayPauseStopButtonState.Pause : PlayPauseStopButtonState.Play,
                    ShuffleEnabled = player.SystemMediaTransportControls.ShuffleEnabled,
                    RepeatMode = player.SystemMediaTransportControls.AutoRepeatMode,
                    SkipBackEnabled = player.SystemMediaTransportControls.IsPreviousEnabled,
                    SkipForwardEnabled = player.SystemMediaTransportControls.IsNextEnabled,
                    TrackData = new TrackModel()
                    {
                        Name = musicProps.Title,
                        Artist = musicProps.Artist ?? musicProps.AlbumArtist,
                        Album = musicProps.AlbumTitle,
                        //Progress = (int)player.TimelineController.Position.TotalSeconds,
                        //Duration = (int)(player.TimelineController.Duration?.TotalSeconds ?? 0),
                    },
                    Artwork = artwork
                };
            }
            else
            {
                return new PlayerStateModel()
                {
                    IsPlaying = false
                };
            }
            */
        }

        internal async Task<byte[]> GetArtwork()
        {
            var player = GetMediaPlayer();

            var thumbnailRef = player?.SystemMediaTransportControls?.DisplayUpdater?.Thumbnail;

            if (thumbnailRef != null)
            {
                try
                {
                    using var stream = await thumbnailRef.OpenReadAsync();
                    using var roStream = stream.AsStreamForRead();

                    byte[] arr = new byte[roStream.Length];

                    await roStream.ReadExactlyAsync(arr);

                    return arr;
                }
                catch { }
            }

            return null;
        }

        private string EnsureArtworkDirectory()
        {
            if (_artworkDirectory == null)
            {
#if UNPACKAGEDDEBUG || UNPACKAGEDRELEASE
                var basePath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
                _artworkDirectory = Path.Combine(basePath, "iTunes.SMTC", "Artwork");
#else
                var baseFolder = ApplicationData.Current.LocalCacheFolder;
                _artworkDirectory = Path.Combine(baseFolder.Path, "Artwork");
#endif
                Directory.CreateDirectory(_artworkDirectory);
            }

            return _artworkDirectory;
        }

        private static string DetectImageExtension(byte[] bytes)
        {
            if (bytes != null && bytes.Length >= 4)
            {
                // PNG: 89 50 4E 47
                if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                    return ".png";
                // JPEG: FF D8 FF
                if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                    return ".jpg";
                // BMP: 42 4D
                if (bytes[0] == 0x42 && bytes[1] == 0x4D)
                    return ".bmp";
                // WEBP: RIFF....WEBP
                if (bytes.Length >= 12 &&
                    bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                    bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                    return ".webp";
            }

            return ".jpg";
        }

        private void CleanupOldArtworkFiles(string directory, string keepFilePath)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "am_artwork_*"))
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

        private static byte[] ReadStreamBytes(Stream stream)
        {
            if (stream == null)
            {
                return null;
            }

            using (stream)
            {
                try
                {
                    if (stream.CanSeek)
                    {
                        stream.Seek(0, SeekOrigin.Begin);
                    }

                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    return ms.Length > 0 ? ms.ToArray() : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        private async Task<byte[]> SaveArtwork(Stream artworkStream)
        {
            byte[] bytes = null;

            if (artworkStream != null)
            {
                try
                {
                    if (artworkStream.CanSeek)
                    {
                        artworkStream.Seek(0, SeekOrigin.Begin);
                    }

                    using var ms = new MemoryStream();
                    await artworkStream.CopyToAsync(ms);
                    if (ms.Length > 0)
                    {
                        bytes = ms.ToArray();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error reading artwork stream");
                }
            }

            return await SaveArtworkBytes(bytes);
        }

        private async Task<byte[]> SaveArtworkBytes(byte[] artworkBytes)
        {
            string artworkDir;
            try
            {
                artworkDir = EnsureArtworkDirectory();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error initializing artwork directory");
                return artworkBytes;
            }

            try
            {
                if (artworkBytes != null && artworkBytes.Length > 0)
                {
                    var ext = DetectImageExtension(artworkBytes);
                    var filePath = Path.Combine(artworkDir, $"am_artwork_{Guid.NewGuid():N}{ext}");

                    await File.WriteAllBytesAsync(filePath, artworkBytes);
                    _artworkUri = new Uri(filePath);
                    CleanupOldArtworkFiles(artworkDir, filePath);
                    return artworkBytes;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error saving artwork file");
            }

            // Fallback to placeholder artwork
            try
            {
                var fallbackPath = Path.Combine(artworkDir, "am_no_artwork.jpg");
                var fallbackBytes = Properties.Resources.no_artwork.ToBytes();
                if (!File.Exists(fallbackPath))
                {
                    await File.WriteAllBytesAsync(fallbackPath, fallbackBytes);
                }
                _artworkUri = new Uri(fallbackPath);
                CleanupOldArtworkFiles(artworkDir, null);
                return fallbackBytes;
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error saving fallback artwork file");
                return null;
            }
        }

        private static async Task<RandomAccessStreamReference> CreateThumbnailFromBytesAsync(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }

            using var memStream = new MemoryStream(bytes, writable: false);
            var ras = await memStream.CopyToRandomAccessStream();
            return RandomAccessStreamReference.CreateFromStream(ras);
        }

        private Task ShowToastNotification(TrackMetadata track)
        {
            if (track != null)
            {
                ResetToastToken();
                var token = toastCts.Token;

                ArtworkDispatcher.TryEnqueue(DispatcherQueuePriority.Low, async () =>
                {
                    try
                    {
                        try
                        {
                            await Task.Delay(100, token);

                            // Wait for any pending artwork save operation to complete
                            if (_currentArtworkSaveOperation != null)
                            {
                                await _currentArtworkSaveOperation.WaitAsync(token);
                            }
                        }
                        catch { }

                        if (token.IsCancellationRequested) return;

                        var notifTag = GetNotificationTag();

                        try
                        {
                            ToastNotificationManagerCompat.History.Remove(notifTag);
                        }
                        catch { }

                        if (token.IsCancellationRequested) return;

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
                        Logger.Error(TAG, ex, "Error showing toast notification");
                    }
                });
            }

            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Dispose managed state (managed objects)
                _ = ArtworkDispatcherCtrl.ShutdownQueueAsync();

                Destroy();
                _statusTimer?.Stop();
                _statusTimer?.Dispose();

                _currentTrack = null;
            }

            base.Dispose(disposing);
        }

        // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
        ~AppleMusicController()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: false);
        }
    }
}
