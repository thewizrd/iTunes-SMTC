using iTunes.SMTC.iTunes.Extensions;
using iTunes.SMTC.iTunes.Model;
using iTunes.SMTC.Remote;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using iTunesLib;
using System.Runtime.InteropServices;
using Windows.Media;

namespace iTunes.SMTC.iTunes
{
    public partial class iTunesController : IRemoteMediaSession
    {
        private readonly object _remoteStateLock = new();
        private PlayerStateModel _remoteStateSnapshot;
        private byte[] _currentArtworkBytes;
        private int _lastPlayerPosition = -1;
        private bool _lastShuffleEnabled = false;
        private MediaPlaybackAutoRepeatMode _lastRepeatMode = MediaPlaybackAutoRepeatMode.None;

        public string DisplayName => "iTunes";
        public bool IsActive => IsInitialized && _iTunesApp != null && (_isPlaying || !_metadataEmpty || _currentTrack != null);
        public bool IsPlaying => _isPlaying;

        public event EventHandler<PlayerStateModel> TrackChanged;
        public event EventHandler<PlayerStateModel> PlayerStateChanged;
        public event EventHandler<ArtworkModel> ArtworkChanged;
        public event EventHandler<TrackModel> PlaybackPositionChanged;

        public Task<PlayerStateModel> GetPlayerStateAsync(bool includeArtwork = false)
        {
            lock (_remoteStateLock)
            {
                var snapshot = _remoteStateSnapshot?.Clone(includeArtwork) ?? new PlayerStateModel
                {
                    SessionId = Key,
                    IsPlaying = false
                };

                return Task.FromResult(snapshot);
            }
        }

        public Task<byte[]> GetArtworkAsync()
        {
            lock (_remoteStateLock)
            {
                return Task.FromResult(_currentArtworkBytes);
            }
        }

        public void SendCommand(RemoteControlCommand command)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_iTunesApp == null)
                    {
                        return;
                    }

                    switch (command)
                    {
                        case RemoteControlCommand.PlayPauseStop:
                            {
                                var state = _iTunesApp.PlayerState;
                                if (state == ITPlayerState.ITPlayerStateRewind || state == ITPlayerState.ITPlayerStateFastForward)
                                {
                                    _iTunesApp.Resume();
                                }
                                else
                                {
                                    _iTunesApp.PlayPause();
                                }

                                _isPlaying = _iTunesApp.PlayerState == ITPlayerState.ITPlayerStatePlaying;
                                var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                                NotifyPlayerStateChanged(snapshot);
                            }
                            break;
                        case RemoteControlCommand.SkipBack:
                            _iTunesApp.BackTrack();
                            break;
                        case RemoteControlCommand.SkipForward:
                            _iTunesApp.NextTrack();
                            break;
                        case RemoteControlCommand.Shuffle:
                            {
                                IITPlaylist currentPlaylist = null;
                                try
                                {
                                    currentPlaylist = _iTunesApp.CurrentPlaylist;
                                    if (currentPlaylist != null && _iTunesApp.CanSetShuffle[currentPlaylist])
                                    {
                                        var nextShuffle = !currentPlaylist.Shuffle;
                                        currentPlaylist.Shuffle = nextShuffle;
                                        _systemMediaTransportControls.ShuffleEnabled = nextShuffle;
                                        _lastShuffleEnabled = nextShuffle;

                                        var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                                        NotifyPlayerStateChanged(snapshot);
                                    }
                                }
                                finally
                                {
                                    if (currentPlaylist != null)
                                    {
                                        try { Marshal.ReleaseComObject(currentPlaylist); } catch { }
                                    }
                                }
                            }
                            break;
                        case RemoteControlCommand.Repeat:
                            {
                                IITPlaylist currentPlaylist = null;
                                try
                                {
                                    currentPlaylist = _iTunesApp.CurrentPlaylist;
                                    if (currentPlaylist != null && _iTunesApp.CanSetSongRepeat[currentPlaylist])
                                    {
                                        var nextMode = currentPlaylist.SongRepeat switch
                                        {
                                            ITPlaylistRepeatMode.ITPlaylistRepeatModeOff => ITPlaylistRepeatMode.ITPlaylistRepeatModeAll,
                                            ITPlaylistRepeatMode.ITPlaylistRepeatModeAll => ITPlaylistRepeatMode.ITPlaylistRepeatModeOne,
                                            ITPlaylistRepeatMode.ITPlaylistRepeatModeOne => ITPlaylistRepeatMode.ITPlaylistRepeatModeOff,
                                            _ => ITPlaylistRepeatMode.ITPlaylistRepeatModeOff
                                        };

                                        currentPlaylist.SongRepeat = nextMode;
                                        var smtcMode = GetRepeatModeFromITunes(nextMode) ?? MediaPlaybackAutoRepeatMode.None;
                                        _systemMediaTransportControls.AutoRepeatMode = smtcMode;
                                        _lastRepeatMode = smtcMode;

                                        var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                                        NotifyPlayerStateChanged(snapshot);
                                    }
                                }
                                finally
                                {
                                    if (currentPlaylist != null)
                                    {
                                        try { Marshal.ReleaseComObject(currentPlaylist); } catch { }
                                    }
                                }
                            }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error executing remote command on iTunes");
                }
            });
        }

        public void SetPlaybackPosition(double timeInSeconds)
        {
            iTunesDispatcher.TryEnqueue(() =>
            {
                try
                {
                    if (_iTunesApp == null)
                    {
                        return;
                    }

                    int targetPos = (int)Math.Max(0, Math.Round(timeInSeconds));
                    if (_currentTrack != null && _currentTrack.EndTime > _currentTrack.StartTime)
                    {
                        targetPos = Math.Clamp(targetPos, _currentTrack.StartTime, _currentTrack.EndTime);
                    }

                    _iTunesApp.PlayerPosition = targetPos;
                    UpdateRemotePlaybackPosition(targetPos, notify: true);
                }
                catch (Exception ex)
                {
                    HandleComFailure(ex, "Error setting iTunes playback position from remote");
                }
            });
        }

        private PlayerStateModel UpdateRemoteStateSnapshot(
            TrackMetadata track,
            bool isPlaying,
            byte[] artworkBytes = null,
            bool updateArtwork = false)
        {
            bool previousEnabled = track != null;
            bool nextEnabled = track != null;
            var playPauseState = isPlaying ? PlayPauseStopButtonState.Pause : PlayPauseStopButtonState.Play;
            bool shuffleEnabled = _lastShuffleEnabled;
            var repeatMode = _lastRepeatMode;
            int position = _lastPlayerPosition >= 0 ? _lastPlayerPosition : 0;

            if (_iTunesApp != null && track != null)
            {
                try
                {
                    _iTunesApp.GetPlayerButtonsState(out previousEnabled, out var playBtnState, out nextEnabled);
                    playPauseState = playBtnState switch
                    {
                        ITPlayButtonState.ITPlayButtonStatePlayEnabled or ITPlayButtonState.ITPlayButtonStatePlayDisabled => PlayPauseStopButtonState.Play,
                        ITPlayButtonState.ITPlayButtonStatePauseEnabled or ITPlayButtonState.ITPlayButtonStatePauseDisabled => PlayPauseStopButtonState.Pause,
                        ITPlayButtonState.ITPlayButtonStateStopEnabled or ITPlayButtonState.ITPlayButtonStateStopDisabled => PlayPauseStopButtonState.Stop,
                        _ => isPlaying ? PlayPauseStopButtonState.Pause : PlayPauseStopButtonState.Play
                    };
                }
                catch { }

                IITPlaylist playlist = null;
                try
                {
                    playlist = _iTunesApp.CurrentPlaylist;
                    if (playlist != null)
                    {
                        shuffleEnabled = playlist.Shuffle;
                        repeatMode = GetRepeatModeFromITunes(playlist.SongRepeat) ?? MediaPlaybackAutoRepeatMode.None;
                        _lastShuffleEnabled = shuffleEnabled;
                        _lastRepeatMode = repeatMode;
                    }
                }
                catch { }
                finally
                {
                    if (playlist != null)
                    {
                        try { Marshal.ReleaseComObject(playlist); } catch { }
                    }
                }

                try
                {
                    position = Math.Max(0, _iTunesApp.PlayerPosition);
                    _lastPlayerPosition = position;
                }
                catch { }
            }
            else if (track == null)
            {
                _lastPlayerPosition = -1;
                playPauseState = PlayPauseStopButtonState.Unknown;
            }

            PlayerStateModel snapshot;
            lock (_remoteStateLock)
            {
                if (updateArtwork)
                {
                    _currentArtworkBytes = artworkBytes;
                }

                snapshot = new PlayerStateModel
                {
                    SessionId = Key,
                    IsPlaying = isPlaying,
                    PlayPauseStopButtonState = playPauseState,
                    ShuffleEnabled = shuffleEnabled,
                    RepeatMode = repeatMode,
                    SkipBackEnabled = previousEnabled,
                    SkipForwardEnabled = nextEnabled,
                    SeekEnabled = track != null && track.Duration > 0,
                    IsRadio = track != null && !track.IsInLibrary && track.Duration <= 0,
                    TrackData = track != null
                        ? new TrackModel
                        {
                            Name = track.Name,
                            Artist = track.Artist,
                            Album = track.Album,
                            Duration = track.Duration,
                            Progress = position
                        }
                        : null,
                    Artwork = track != null ? _currentArtworkBytes : null
                };

                _remoteStateSnapshot = snapshot;
            }

            return snapshot;
        }

        private void ClearRemoteStateSnapshot(bool notify)
        {
            PlayerStateModel emptyState;
            lock (_remoteStateLock)
            {
                _currentArtworkBytes = null;
                _lastPlayerPosition = -1;
                emptyState = new PlayerStateModel
                {
                    SessionId = Key,
                    IsPlaying = false
                };
                _remoteStateSnapshot = emptyState;
            }

            if (notify)
            {
                NotifyTrackChanged(emptyState);
            }
        }

        private void UpdateRemoteArtwork(byte[] artworkBytes)
        {
            lock (_remoteStateLock)
            {
                _currentArtworkBytes = artworkBytes;
                if (_remoteStateSnapshot != null)
                {
                    _remoteStateSnapshot.Artwork = artworkBytes;
                }
            }

            if (ArtworkChanged?.HasListeners() == true)
            {
                ArtworkChanged?.Invoke(this, new ArtworkModel { Artwork = artworkBytes });
            }
        }

        private void UpdateRemotePlaybackPosition(int positionSeconds, bool notify)
        {
            _lastPlayerPosition = positionSeconds;

            lock (_remoteStateLock)
            {
                if (_remoteStateSnapshot?.TrackData != null)
                {
                    _remoteStateSnapshot.TrackData.Progress = positionSeconds;
                }
            }

            if (notify && PlaybackPositionChanged?.HasListeners() == true)
            {
                PlaybackPositionChanged?.Invoke(this, new TrackModel { Progress = positionSeconds });
            }
        }

        private void CheckAndNotifyPlaylistModeChanges()
        {
            if (_iTunesApp == null || _currentTrack == null)
            {
                return;
            }

            IITPlaylist playlist = null;
            try
            {
                playlist = _iTunesApp.CurrentPlaylist;
                if (playlist == null)
                {
                    return;
                }

                var shuffle = playlist.Shuffle;
                var repeat = GetRepeatModeFromITunes(playlist.SongRepeat) ?? MediaPlaybackAutoRepeatMode.None;

                if (shuffle != _lastShuffleEnabled || repeat != _lastRepeatMode)
                {
                    _lastShuffleEnabled = shuffle;
                    _lastRepeatMode = repeat;

                    _systemMediaTransportControls.ShuffleEnabled = shuffle;
                    _systemMediaTransportControls.AutoRepeatMode = repeat;

                    var snapshot = UpdateRemoteStateSnapshot(_currentTrack, _isPlaying);
                    NotifyPlayerStateChanged(snapshot);
                }
            }
            catch { }
            finally
            {
                if (playlist != null)
                {
                    try { Marshal.ReleaseComObject(playlist); } catch { }
                }
            }
        }

        private void NotifyTrackChanged(PlayerStateModel state)
        {
            if (TrackChanged?.HasListeners() == true)
            {
                TrackChanged?.Invoke(this, state?.Clone(includeArtwork: true));
            }
        }

        private void NotifyPlayerStateChanged(PlayerStateModel state)
        {
            if (PlayerStateChanged?.HasListeners() == true)
            {
                PlayerStateChanged?.Invoke(this, state?.Clone(includeArtwork: false));
            }
        }
    }
}
