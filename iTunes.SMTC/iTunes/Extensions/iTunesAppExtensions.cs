using iTunesLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using iTunes.SMTC.iTunes.Model;

namespace iTunes.SMTC.iTunes.Extensions
{
    public static class iTunesAppExtensions
    {
        public static TrackMetadata GetMetadata(this IITTrack track)
        {
            if (track == null)
            {
                return null;
            }

            var metadata = new TrackMetadata();

            try
            {
                metadata.DatabaseID = track.TrackDatabaseID;
                metadata.Artist = track.Artist;
                metadata.Album = track.Album;
                metadata.Name = track.Name;
                metadata.TrackNumber = (uint)Math.Max(0, track.TrackNumber);

                metadata.StartTime = track.Start;
                metadata.EndTime = track.Finish;
                metadata.Duration = track.Duration;

                metadata.Artwork = track.Artwork?.Cast<IITArtwork>()?.FirstOrDefault();
                return metadata;
            }
            catch (Exception ex)
            {
                metadata.Dispose();
                SentrySdk.CaptureException(ex);
                return null;
            }
        }

        public static void PlayOrResume(this iTunesApp _iTunesApp)
        {
            var playerState = _iTunesApp?.PlayerState ?? ITPlayerState.ITPlayerStateStopped;

            if (playerState == ITPlayerState.ITPlayerStateRewind || playerState == ITPlayerState.ITPlayerStateFastForward)
            {
                _iTunesApp?.Resume();
            }
            else
            {
                _iTunesApp?.Play();
            }
        }

        public static void PauseOrResume(this iTunesApp _iTunesApp)
        {
            var playerState = _iTunesApp?.PlayerState ?? ITPlayerState.ITPlayerStateStopped;

            if (playerState == ITPlayerState.ITPlayerStateRewind || playerState == ITPlayerState.ITPlayerStateFastForward)
            {
                _iTunesApp?.Resume();
            }
            else
            {
                _iTunesApp?.Pause();
            }
        }
    }
}
