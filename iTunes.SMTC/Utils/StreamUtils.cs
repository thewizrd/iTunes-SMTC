using Windows.Storage.Streams;

namespace iTunes.SMTC.Utils
{
    public static class StreamUtils
    {
        public static async Task<IRandomAccessStream> CopyToRandomAccessStream(this Stream stream)
        {
            if (stream.CanSeek)
            {
                stream.Seek(0, SeekOrigin.Begin);
            }
            else
            {
                stream.Position = 0;
            }

            var randomAccessStream = new InMemoryRandomAccessStream();
            using (var outputStream = randomAccessStream.GetOutputStreamAt(0))
            {
                stream.CopyTo(outputStream.AsStreamForWrite());
                await outputStream.FlushAsync();
            }
            return randomAccessStream;
        }
    }
}
