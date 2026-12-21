using iTunes.SMTC.iTunes.Model;
using iTunes.SMTC.Logging;
using iTunesLib;
using System.Runtime.InteropServices;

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

                metadata.IsInLibrary = IsTrackInLibrary(track);

                var artworkCollection = track.Artwork;
                if (artworkCollection != null)
                {
                    try
                    {
                        if (artworkCollection.Count > 0)
                        {
                            metadata.Artwork = artworkCollection[1];
                        }
                    }
                    finally
                    {
                        try { Marshal.ReleaseComObject(artworkCollection); } catch { }
                    }
                }

                return metadata;
            }
            catch (Exception ex)
            {
                metadata.Dispose();
                Logger.WriteLine(LoggerLevel.Error, ex);
                return null;
            }
        }

        private static bool IsTrackInLibrary(IITTrack track)
        {
            if (track.TrackDatabaseID <= 0 || track.Kind != ITTrackKind.ITTrackKindFile)
            {
                return false;
            }

            IITPlaylist playlist = null;
            IITSource source = null;
            try
            {
                playlist = track.Playlist;
                if (playlist == null)
                {
                    return false;
                }

                source = playlist.Source;
                return source != null && source.Kind == ITSourceKind.ITSourceKindLibrary;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (source != null)
                {
                    try { Marshal.ReleaseComObject(source); } catch { }
                }
                if (playlist != null)
                {
                    try { Marshal.ReleaseComObject(playlist); } catch { }
                }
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
