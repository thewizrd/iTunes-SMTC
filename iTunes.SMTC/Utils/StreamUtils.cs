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
            using (var writeStream = outputStream.AsStreamForWrite())
            {
                await stream.CopyToAsync(writeStream);
                await writeStream.FlushAsync();
                await outputStream.FlushAsync();
            }
            randomAccessStream.Seek(0);
            return randomAccessStream;
        }
    }
}
