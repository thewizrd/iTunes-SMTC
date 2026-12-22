using iTunes.SMTC.Remote.Model;

namespace iTunes.SMTC.Remote
{
    public interface IRemoteMediaSession
    {
        string Key { get; }
        string DisplayName { get; }
        bool IsActive { get; }
        bool IsPlaying { get; }

        event EventHandler<PlayerStateModel> TrackChanged;
        event EventHandler<PlayerStateModel> PlayerStateChanged;
        event EventHandler<ArtworkModel> ArtworkChanged;
        event EventHandler<TrackModel> PlaybackPositionChanged;

        Task<PlayerStateModel> GetPlayerStateAsync(bool includeArtwork = false);
        Task<byte[]> GetArtworkAsync();
        void SendCommand(RemoteControlCommand command);
        void SetPlaybackPosition(double timeInSeconds);
    }
}
