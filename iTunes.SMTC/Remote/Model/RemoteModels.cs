namespace iTunes.SMTC.Remote.Model
{
    public enum RemoteControlCommand
    {
        Shuffle,
        SkipBack,
        PlayPauseStop,
        SkipForward,
        Repeat
    }

    public enum PlayPauseStopButtonState
    {
        Unknown,
        Play,
        Pause,
        Stop
    }

    public sealed class VolumeState
    {
        public double Volume { get; set; }
        public bool IsMuted { get; set; }

        public VolumeState Clone() => new()
        {
            Volume = Volume,
            IsMuted = IsMuted
        };

        public override bool Equals(object obj)
        {
            return obj is VolumeState state &&
                   Volume == state.Volume &&
                   IsMuted == state.IsMuted;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Volume, IsMuted);
        }
    }

    public class ArtworkModel
    {
        public byte[] Artwork { get; set; }
    }

    public record EventMessage(
        EventType EventType,
        object Payload
    );

    public enum EventType
    {
        Unknown,
        TrackChange,
        PlayerStateChanged,
        ArtworkChanged,
        VolumeChanged,
        PlaybackPositionChanged,
        SessionsChanged
    }

    public sealed class SessionInfo
    {
        public string Key { get; set; }
        public string DisplayName { get; set; }
        public bool IsActive { get; set; }
        public bool IsPlaying { get; set; }
        public bool IsSelected { get; set; }
    }

    public sealed class ServerInfo
    {
        public string MachineName { get; set; }
    }
}
