using Windows.Media;

namespace iTunes.SMTC.Remote.Model
{
    public class PlayerStateModel
    {
        public string SessionId { get; set; }

        public bool IsPlaying { get; set; }
        public PlayPauseStopButtonState PlayPauseStopButtonState { get; set; } = PlayPauseStopButtonState.Unknown;
        public MediaPlaybackAutoRepeatMode RepeatMode { get; set; } = MediaPlaybackAutoRepeatMode.None;
        public bool ShuffleEnabled { get; set; }
        public bool SkipBackEnabled { get; set; }
        public bool SkipForwardEnabled { get; set; }
        public bool SeekEnabled { get; set; }

        public byte[] Artwork { get; set; }
        public TrackModel TrackData { get; set; }

        public bool IsRadio { get; set; }

        public VolumeState VolumeState { get; set; }

        public PlayerStateModel Clone(bool includeArtwork = true)
        {
            return new PlayerStateModel
            {
                SessionId = SessionId,
                IsPlaying = IsPlaying,
                PlayPauseStopButtonState = PlayPauseStopButtonState,
                RepeatMode = RepeatMode,
                ShuffleEnabled = ShuffleEnabled,
                SkipBackEnabled = SkipBackEnabled,
                SkipForwardEnabled = SkipForwardEnabled,
                SeekEnabled = SeekEnabled,
                Artwork = includeArtwork ? Artwork : null,
                TrackData = TrackData != null
                    ? new TrackModel
                    {
                        Name = TrackData.Name,
                        Artist = TrackData.Artist,
                        Album = TrackData.Album,
                        Duration = TrackData.Duration,
                        Progress = TrackData.Progress
                    }
                    : null,
                IsRadio = IsRadio,
                VolumeState = VolumeState?.Clone()
            };
        }
    }

    public class TrackModel
    {
        public string Name { get; set; }
        public string Artist { get; set; }
        public string Album { get; set; }

        /// <summary>
        /// Duration of track in seconds
        /// </summary>
        public int Duration { get; set; }

        /// <summary>
        /// Current progress on track in seconds
        /// </summary>
        public int Progress { get; set; }
    }
}
