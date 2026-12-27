using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using NPSMLib;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;

namespace iTunes.SMTC.AppleMusic
{
    public partial class AppleMusicController
    {
        private NowPlayingSessionManager NPSManager;
        private NowPlayingSession MediaSession;
        private MediaPlaybackDataSource MediaPlaybackSource;
        private NPSMInfo _npsmInfo;
        private CancellationTokenSource _npsmCts;

        private bool UseMediaSession = false;

        private void StartNPSMService()
        {
            StopNPSMService();

            var cts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _npsmCts, cts);
            try
            {
                previous?.Cancel();
                previous?.Dispose();
            }
            catch { }

            _ = InitializeNPSMServiceAsync(cts.Token);
        }

        private async Task InitializeNPSMServiceAsync(CancellationToken token)
        {
            var retryDelay = TimeSpan.FromSeconds(15);

            while (!token.IsCancellationRequested && !_isControllerStopped)
            {
                var manager = await NpsmHelper.CreateSessionManagerAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);

                if (token.IsCancellationRequested || _isControllerStopped)
                {
                    return;
                }

                if (manager != null)
                {
                    try
                    {
                        NPSManager = manager;
                        manager.SessionListChanged += NPSManager_SessionsChanged;

                        if (token.IsCancellationRequested || _isControllerStopped)
                        {
                            StopNPSMService();
                            return;
                        }

                        ReloadSessions(manager);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error attaching NPSM service");
                        var failedManager = Interlocked.Exchange(ref NPSManager, null);
                        if (failedManager != null)
                        {
                            _ = Task.Run(() =>
                            {
                                try { failedManager.SessionListChanged -= NPSManager_SessionsChanged; } catch { }
                            });
                        }
                    }
                }

                // Fallback timer keeps running while NPSM is unavailable; retry periodically in background
                if (!_isControllerStopped)
                {
                    try { _statusTimer?.Start(); } catch { }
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

        private void NPSManager_SessionsChanged(object sender, NowPlayingSessionManagerEventArgs args)
        {
            if (_isControllerStopped || NPSManager == null)
            {
                return;
            }

            try
            {
                if (args.NotificationType == NowPlayingSessionManagerNotificationType.SessionCreated)
                {
                    // No sessions available; reload else ignore
                    if (MediaSession == null)
                    {
                        ReloadSessions(sender as NowPlayingSessionManager ?? NPSManager);
                    }
                }
                else if (args.NotificationType == NowPlayingSessionManagerNotificationType.CurrentSessionChanged)
                {
                    // ignore
                }
                else if (args.NotificationType == NowPlayingSessionManagerNotificationType.SessionDisconnected)
                {
                    if (MediaSession != null && Equals(MediaSession.GetSessionInfo(), args.NowPlayingSessionInfo))
                    {
                        ReloadSessions(sender as NowPlayingSessionManager ?? NPSManager);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error handling NPSM session list change");
            }
        }

        private void ReloadSessions(NowPlayingSessionManager sessionManager)
        {
            try
            {
                // If a session is available disable FlaUI fallback
                UnloadSession();
                MediaSession = sessionManager?.GetSessions()?.FirstOrDefault(s => s.SourceAppId?.Contains("AppleMusic") == true);

                if (_statusTimer != null && !_isControllerStopped)
                {
                    _statusTimer.Stop();
                    _statusTimer.Interval = MediaSession != null ? 5000 : 1000;
                    _statusTimer.Start();
                }

                LoadSession();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error reloading NPSM sessions");
                UnloadSession();
            }
        }

        private void LoadSession()
        {
            if (MediaSession != null)
            {
                try
                {
                    MediaPlaybackSource = MediaSession.ActivateMediaPlaybackDataSource();
                    MediaPlaybackSource.MediaPlaybackDataChanged += MediaPlaybackSource_MediaPlaybackDataChanged;

                    _npsmInfo = new NPSMInfo();

                    UpdatePlayer(MediaPlaybackSource);

                    if (TrackChanged?.HasListeners() == true)
                    {
                        if (UseMediaSession && _npsmInfo != null)
                        {
                            TrackChanged?.Invoke(this, _npsmInfo.ToPlayerStateModel(true));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error loading NPSM session");
                    UnloadSession();
                }
            }
        }

        private void StopNPSMService()
        {
            var cts = Interlocked.Exchange(ref _npsmCts, null);
            try
            {
                cts?.Cancel();
                cts?.Dispose();
            }
            catch { }

            UnloadSession();

            // Unregister events asynchronously so a hung NPSM service cannot block the UI thread
            var manager = Interlocked.Exchange(ref NPSManager, null);
            if (manager != null)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        manager.SessionListChanged -= NPSManager_SessionsChanged;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error stopping NPSM service");
                    }
                });
            }
        }

        private void UnloadSession()
        {
            var source = Interlocked.Exchange(ref MediaPlaybackSource, null);
            MediaSession = null;
            _npsmInfo = null;

            if (source != null)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        source.MediaPlaybackDataChanged -= MediaPlaybackSource_MediaPlaybackDataChanged;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(TAG, ex, "Error unloading NPSM session");
                    }
                });
            }
        }

        private void UpdatePlayer(MediaPlaybackDataSource source)
        {
            UpdateMediaProperties(source);
            UpdateTimeline(source);
            UpdatePlaybackInfo(source);
        }

        private void UpdateMediaProperties(MediaPlaybackDataSource source, bool emitArtworkChangedEvent = true)
        {
            var mediaObjectInfo = source.GetMediaObjectInfo();
            var prevTrackKey = _npsmInfo?.TrackData != null
                ? $"{_npsmInfo.TrackData.Name}|{_npsmInfo.TrackData.Artist}|{_npsmInfo.TrackData.Album}"
                : null;
            var prevArtwork = _npsmInfo?.TrackData?.Artwork;

            if (_npsmInfo != null)
            {
                _npsmInfo.TrackData.Name = mediaObjectInfo.Title;
                _npsmInfo.TrackData.Artist = mediaObjectInfo.Artist;
                _npsmInfo.TrackData.Album = mediaObjectInfo.AlbumTitle;

                if (string.IsNullOrWhiteSpace(_npsmInfo.TrackData.Artist) && !string.IsNullOrWhiteSpace(mediaObjectInfo.AlbumArtist))
                {
                    _npsmInfo.TrackData.Artist = mediaObjectInfo.AlbumArtist;
                }

                // Artist and Album name are sent together separated by " — " character
                // Split the two to get the names separately
                if (_npsmInfo.TrackData.Artist?.Contains(" — ") == true)
                {
                    var artistAlbumInfos = _npsmInfo.TrackData.Artist.Split(" — ");

                    // Note: If more than 2 than last part is likely station name
                    if (artistAlbumInfos.Length >= 2)
                    {
                        _npsmInfo.TrackData.Artist = artistAlbumInfos[0];
                        _npsmInfo.TrackData.Album = artistAlbumInfos[1];
                    }
                }
            }

            SystemMediaTransportControlsDisplayUpdater updater = _systemMediaTransportControls.DisplayUpdater;
            updater.ClearAll();

            if (_npsmInfo != null)
            {
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = _npsmInfo?.TrackData?.Name;
                updater.MusicProperties.Artist = _npsmInfo?.TrackData?.Artist;
                updater.MusicProperties.AlbumTitle = _npsmInfo?.TrackData?.Album;

                var newTrackKey = $"{_npsmInfo.TrackData.Name}|{_npsmInfo.TrackData.Artist}|{_npsmInfo.TrackData.Album}";
                bool isNewTrack = !string.Equals(prevTrackKey, newTrackKey, StringComparison.Ordinal);

                // Read thumbnail bytes synchronously so TrackChanged includes the new artwork immediately (no placeholder flash)
                var thumbnailBytes = ReadStreamBytes(source.GetThumbnailStream());

                if (thumbnailBytes != null)
                {
                    bool artworkChanged = prevArtwork == null || !thumbnailBytes.AsSpan().SequenceEqual(prevArtwork);
                    _npsmInfo.TrackData.Artwork = thumbnailBytes;

                    ResetArtworkToken();
                    var token = artworkCts.Token;

                    var artworkTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _currentArtworkSaveOperation = artworkTask.Task;

                    var shouldEmitArtworkChanged = emitArtworkChangedEvent && artworkChanged && !isNewTrack;
                    var enqueued = ArtworkDispatcher.TryEnqueue(async () =>
                    {
                        try
                        {
                            if (token.IsCancellationRequested) return;

                            await SaveArtworkBytes(thumbnailBytes);

                            if (token.IsCancellationRequested) return;

                            var thumbnail = await CreateThumbnailFromBytesAsync(thumbnailBytes);

                            if (token.IsCancellationRequested) return;

                            updater.Thumbnail = thumbnail;
                            updater.Update();

                            if (token.IsCancellationRequested) return;

                            if (shouldEmitArtworkChanged && ArtworkChanged?.HasListeners() == true)
                            {
                                ArtworkChanged?.Invoke(this, new ArtworkModel { Artwork = thumbnailBytes });
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Error(TAG, ex, "Error saving NPSM artwork");
                        }
                        finally
                        {
                            artworkTask.TrySetResult(true);
                        }
                    });

                    if (!enqueued)
                    {
                        artworkTask.TrySetResult(true);
                    }
                }
                else if (isNewTrack)
                {
                    _npsmInfo.TrackData.Artwork = null;
                }

                _currentTrack = _npsmInfo?.TrackData;
                _metadataEmpty = false;
                UseMediaSession = (!_npsmInfo?.TrackData?.IsEmpty) ?? false;
            }
            else
            {
                _currentTrack = null;
                _isPlaying = false;
                _metadataEmpty = true;
                UseMediaSession = false;
            }

            _systemMediaTransportControls.IsEnabled = !_metadataEmpty;
            updater.Update();
        }

        private void UpdateTimeline(MediaPlaybackDataSource source)
        {
            var timelineProperties = source.GetMediaTimelineProperties();

            _systemMediaTransportControls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties()
            {
                StartTime = timelineProperties.StartTime,
                EndTime = timelineProperties.EndTime,
                Position = timelineProperties.Position,
                MaxSeekTime = timelineProperties.MaxSeekTime,
                MinSeekTime = timelineProperties.MinSeekTime
            });

            if (_npsmInfo != null)
            {
                _npsmInfo.TrackProgress = (int)timelineProperties.Position.TotalSeconds;

                if (_npsmInfo.TrackData != null)
                {
                    _npsmInfo.TrackData.Duration = (int)timelineProperties.EndTime.TotalSeconds;
                }
            }
        }

        private void UpdatePlaybackInfo(MediaPlaybackDataSource source)
        {
            var playbackInfo = source.GetMediaPlaybackInfo();

            var playerCapabilities = playbackInfo.PlaybackCaps;
            var playerValidProps = playbackInfo.PropsValid;

            if (_npsmInfo != null)
            {
                _isPlaying = _npsmInfo.IsPlaying = (playerValidProps.HasFlag(MediaPlaybackProps.State) ? playbackInfo.PlaybackState : MediaPlaybackState.Unknown) switch
                {
                    MediaPlaybackState.Playing => true,
                    _ => false,
                };

                _systemMediaTransportControls.IsPreviousEnabled = _npsmInfo.IsPreviousEnabled = playerCapabilities.HasFlag(MediaPlaybackCapabilities.Previous);
                _systemMediaTransportControls.IsNextEnabled = _npsmInfo.IsNextEnabled = playerCapabilities.HasFlag(MediaPlaybackCapabilities.Next);
                _systemMediaTransportControls.IsPauseEnabled = _npsmInfo.IsPauseEnabled = playerCapabilities.HasFlag(MediaPlaybackCapabilities.PlayPauseToggle);
                _systemMediaTransportControls.IsPlayEnabled = _npsmInfo.IsPlayEnabled = playerCapabilities.HasFlag(MediaPlaybackCapabilities.Play);
                _systemMediaTransportControls.IsStopEnabled = _npsmInfo.IsStopEnabled = playerCapabilities.HasFlag(MediaPlaybackCapabilities.Stop);

                if (playerValidProps.HasFlag(MediaPlaybackProps.State))
                {
                    _systemMediaTransportControls.PlaybackStatus = playbackInfo.PlaybackState switch
                    {
                        MediaPlaybackState.Closed => MediaPlaybackStatus.Closed,
                        MediaPlaybackState.Opened => MediaPlaybackStatus.Paused,
                        MediaPlaybackState.Changing => MediaPlaybackStatus.Changing,
                        MediaPlaybackState.Playing => MediaPlaybackStatus.Playing,
                        MediaPlaybackState.Paused => MediaPlaybackStatus.Paused,
                        _ => MediaPlaybackStatus.Stopped,
                    };
                }
            }
        }

        private void MediaPlaybackSource_MediaPlaybackDataChanged(object sender, MediaPlaybackDataChangedArgs e)
        {
            if (_isControllerStopped || MediaPlaybackSource == null)
            {
                return;
            }

            try
            {
                switch (e.DataChangedEvent)
                {
                    case MediaPlaybackDataChangedEvent.PlaybackInfoChanged:
                        {
                            var wasPlaying = _isPlaying;
                            UpdatePlaybackInfo(e.MediaPlaybackDataSource);

                            // Queue up notification
                            if (!wasPlaying && _isPlaying)
                            {
                                if (Settings.ShowTrackToast)
                                {
                                    _ = ShowToastNotification(_currentTrack);
                                }
                            }

                            if (((!wasPlaying && _isPlaying) || (!_isPlaying && wasPlaying)) && PlayerStateChanged?.HasListeners() == true)
                            {
                                var state = !UseMediaSession
                                    ? GetAMPlayerInfo()?.ToPlayerStateModel(true)
                                    : _npsmInfo?.ToPlayerStateModel(true);

                                if (state != null)
                                {
                                    PlayerStateChanged?.Invoke(this, state);
                                }
                            }
                        }
                        break;
                    case MediaPlaybackDataChangedEvent.MediaInfoChanged:
                        {
                            var prevTrack = _currentTrack?.Copy();
                            UpdateMediaProperties(e.MediaPlaybackDataSource);

                            // Queue up notification
                            if ((prevTrack == null || !Equals(prevTrack, _currentTrack)))
                            {
                                if (Settings.ShowTrackToast)
                                {
                                    _ = ShowToastNotification(_currentTrack);
                                }

                                // Skip empty track events
                                if (!(_isPlaying && _currentTrack?.IsEmpty == true) && TrackChanged?.HasListeners() == true && _npsmInfo != null)
                                {
                                    TrackChanged?.Invoke(this, _npsmInfo.ToPlayerStateModel(true));
                                }
                            }
                        }
                        break;
                    case MediaPlaybackDataChangedEvent.TimelinePropertiesChanged:
                        {
                            var prevTrack = _currentTrack?.Copy();
                            UpdateTimeline(e.MediaPlaybackDataSource);

                            // Queue up notification
                            if (_currentTrack != null && _npsmInfo != null && Equals(prevTrack, _currentTrack) && (_npsmInfo.TrackProgress == 0 || _npsmInfo.TrackProgress == _currentTrack.Duration))
                            {
                                if (TrackChanged?.HasListeners() == true)
                                {
                                    var state = !UseMediaSession
                                        ? GetAMPlayerInfo()?.ToPlayerStateModel(true)
                                        : _npsmInfo?.ToPlayerStateModel(true);

                                    if (state != null)
                                    {
                                        TrackChanged?.Invoke(this, state);
                                    }
                                }
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error handling NPSM media playback data change");
            }
        }
    }
}
