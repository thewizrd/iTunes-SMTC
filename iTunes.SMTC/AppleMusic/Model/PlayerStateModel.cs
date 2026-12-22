using iTunes.SMTC.Remote.Model;

namespace iTunes.SMTC.AppleMusic.Model
{
    public static class PlayerStateModelExtensions
    {
        public static PlayerStateModel ToPlayerStateModel(this AMPlayerInfo playerInfo, bool includeArtwork = false)
        {
            if (playerInfo.TrackData != null)
            {
                var artwork = includeArtwork ? playerInfo.TrackData.Artwork : null;

                return new PlayerStateModel()
                {
                    SessionId = "AMPreview",
                    IsPlaying = playerInfo.IsPlaying,
                    PlayPauseStopButtonState = playerInfo.PlayPauseStopButtonState,
                    ShuffleEnabled = playerInfo.ShuffleEnabled,
                    RepeatMode = playerInfo.RepeatMode,
                    SkipBackEnabled = playerInfo.SkipBackEnabled,
                    SkipForwardEnabled = playerInfo.SkipForwardEnabled,
                    SeekEnabled = playerInfo.SeekEnabled,
                    TrackData = new TrackModel()
                    {
                        Name = playerInfo.TrackData?.Name,
                        Artist = playerInfo.TrackData?.Artist,
                        Album = playerInfo.TrackData?.Album,
                        Progress = playerInfo.TrackProgress,
                        Duration = playerInfo.TrackData?.Duration ?? 0,
                    },
                    Artwork = artwork,
                    IsRadio = playerInfo.IsRadio,
                    VolumeState = playerInfo.VolumeState,
                };
            }
            else
            {
                return new PlayerStateModel()
                {
                    SessionId = "AMPreview",
                    IsPlaying = false
                };
            }
        }

        public static PlayerStateModel ToPlayerStateModel(this NPSMInfo playerInfo, bool includeArtwork = false)
        {
            if (playerInfo.TrackData != null)
            {
                var artwork = includeArtwork ? playerInfo.TrackData.Artwork : null;

                return new PlayerStateModel()
                {
                    SessionId = "AMPreview",
                    IsPlaying = playerInfo.IsPlaying,
                    PlayPauseStopButtonState = playerInfo.IsPlaying ? PlayPauseStopButtonState.Pause : PlayPauseStopButtonState.Play,
                    ShuffleEnabled = playerInfo.ShuffleEnabled,
                    RepeatMode = playerInfo.RepeatMode,
                    SkipBackEnabled = playerInfo.IsPreviousEnabled,
                    SkipForwardEnabled = playerInfo.IsNextEnabled,
                    SeekEnabled = playerInfo.SeekEnabled,
                    IsRadio = playerInfo.IsRadio,
                    TrackData = new TrackModel()
                    {
                        Name = playerInfo.TrackData?.Name,
                        Artist = playerInfo.TrackData?.Artist,
                        Album = playerInfo.TrackData?.Album,
                        Progress = playerInfo.TrackProgress,
                        Duration = playerInfo.TrackData?.Duration ?? 0,
                    },
                    Artwork = artwork,
                    VolumeState = playerInfo.VolumeState
                };
            }
            else
            {
                return new PlayerStateModel()
                {
                    SessionId = "AMPreview",
                    IsPlaying = false
                };
            }
        }
    }
}
