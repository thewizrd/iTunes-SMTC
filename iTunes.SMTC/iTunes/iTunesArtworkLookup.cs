using iTunes.SMTC.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace iTunes.SMTC.iTunes
{
    internal static partial class iTunesArtworkLookup
    {
        private const string TAG = nameof(iTunesArtworkLookup);
        private const int MAX_CACHE_ENTRIES = 100;

        private static readonly HttpClient sHttpClient = CreateHttpClient();
        private static readonly ConcurrentDictionary<string, byte[]> sCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string sStorefrontCountry = GetStorefrontCountry();

        [GeneratedRegex(@"\s*[\(\[](?:feat\.?|ft\.?|featuring|with)\s+[^\)\]]+[\)\]]", RegexOptions.IgnoreCase)]
        private static partial Regex FeaturedParentheticalRegex();

        [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring)\s+.+$", RegexOptions.IgnoreCase)]
        private static partial Regex FeaturedSuffixRegex();

        [GeneratedRegex(@"\s*-\s*(?:Single|EP)\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex AlbumTypeSuffixRegex();

        [GeneratedRegex(@"\s*[\(\[](?:deluxe|expanded|remaster(?:ed)?|explicit|clean|bonus\s+track|anniversary|collector|special|standard|edition|version)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
        private static partial Regex AlbumEditionRegex();

        [GeneratedRegex(@"<script\b[^>]*\bid=[""']serialized-server-data[""'][^>]*>(?<json>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex SerializedServerDataRegex();

        [GeneratedRegex(@"/\d+x\d+[a-z0-9\-]*\.(?:jpg|jpeg|png|webp)$", RegexOptions.IgnoreCase)]
        private static partial Regex MzStaticSizeSuffixRegex();

        private static HttpClient CreateHttpClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            };
            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            return client;
        }

        private static string GetStorefrontCountry()
        {
            try
            {
                var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                if (!string.IsNullOrWhiteSpace(region) && region.Length == 2)
                {
                    return region.ToUpperInvariant();
                }
            }
            catch { }

            return "US";
        }

        private static string BuildCacheKey(string artist, string album, string name)
        {
            return $"{artist?.Trim() ?? string.Empty}|{album?.Trim() ?? string.Empty}|{name?.Trim() ?? string.Empty}";
        }

        public static bool TryGetCachedArtwork(string artist, string album, string name, out byte[] bytes)
        {
            var key = BuildCacheKey(artist, album, name);
            if (key == "||")
            {
                bytes = null;
                return false;
            }

            return sCache.TryGetValue(key, out bytes);
        }

        public static async Task<byte[]> FetchArtworkAsync(
            string artist,
            string album,
            string name,
            int durationSeconds,
            uint trackNumber,
            CancellationToken cancellationToken)
        {
            artist = artist?.Trim();
            album = album?.Trim();
            name = name?.Trim();

            if (string.IsNullOrEmpty(name) || (string.IsNullOrEmpty(artist) && string.IsNullOrEmpty(album)))
            {
                return null;
            }

            var cacheKey = BuildCacheKey(artist, album, name);
            if (sCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            try
            {
                var cleanName = StripFeatured(name);
                var primaryArtist = ExtractPrimaryArtist(artist);
                var cleanAlbum = StripAlbumNoise(album);

                var songTerm = string.Join(' ', new[] { primaryArtist, cleanName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                var fullTerm = string.Join(' ', new[] { primaryArtist, cleanName, cleanAlbum }.Where(s => !string.IsNullOrWhiteSpace(s)));
                string artworkUrl = null;

                // 1. Primary fallback: Apple Music web search (https://music.apple.com/{region}/search?term={searchTerm})
                // Include artist, track name, and album first for accurate album-specific artwork.
                artworkUrl = await SearchAppleMusicWebArtworkUrlAsync(
                    sStorefrontCountry,
                    fullTerm,
                    artist,
                    album,
                    name,
                    cancellationToken);

                if (artworkUrl == null && !string.Equals(songTerm, fullTerm, StringComparison.OrdinalIgnoreCase))
                {
                    artworkUrl = await SearchAppleMusicWebArtworkUrlAsync(
                        sStorefrontCountry,
                        songTerm,
                        artist,
                        album,
                        name,
                        cancellationToken);
                }

                if (artworkUrl == null && !string.IsNullOrWhiteSpace(cleanAlbum))
                {
                    var albumTerm = string.Join(' ', new[] { primaryArtist, cleanAlbum }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (!string.Equals(albumTerm, fullTerm, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(albumTerm, songTerm, StringComparison.OrdinalIgnoreCase))
                    {
                        artworkUrl = await SearchAppleMusicWebArtworkUrlAsync(
                            sStorefrontCountry,
                            albumTerm,
                            artist,
                            album,
                            name,
                            cancellationToken);
                    }
                }

                // 2. Secondary fallback: iTunes Search API (primary artist + clean song name)
                if (artworkUrl == null)
                {
                    artworkUrl = await SearchArtworkUrlAsync(
                        songTerm,
                        entity: "song",
                        attribute: null,
                        country: sStorefrontCountry,
                        artist,
                        album,
                        name,
                        durationSeconds,
                        trackNumber,
                        cancellationToken);
                }

                // Search by song title attribute (helps with multi-artist collaborations)
                if (artworkUrl == null && !string.IsNullOrWhiteSpace(cleanName))
                {
                    artworkUrl = await SearchArtworkUrlAsync(
                        cleanName,
                        entity: "song",
                        attribute: "songTerm",
                        country: sStorefrontCountry,
                        artist,
                        album,
                        name,
                        durationSeconds,
                        trackNumber,
                        cancellationToken);
                }

                // Search by album + primary artist
                if (artworkUrl == null && !string.IsNullOrWhiteSpace(cleanAlbum))
                {
                    var albumTerm = string.Join(' ', new[] { primaryArtist, cleanAlbum }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    artworkUrl = await SearchArtworkUrlAsync(
                        albumTerm,
                        entity: "album",
                        attribute: null,
                        country: sStorefrontCountry,
                        artist,
                        album,
                        name,
                        durationSeconds,
                        trackNumber,
                        cancellationToken);
                }

                // Regional fallback on iTunes Search API: retry primary query on US storefront
                if (artworkUrl == null && !string.Equals(sStorefrontCountry, "US", StringComparison.OrdinalIgnoreCase))
                {
                    artworkUrl = await SearchArtworkUrlAsync(
                        songTerm,
                        entity: "song",
                        attribute: null,
                        country: "US",
                        artist,
                        album,
                        name,
                        durationSeconds,
                        trackNumber,
                        cancellationToken);
                }

                if (string.IsNullOrEmpty(artworkUrl))
                {
                    return null;
                }

                var bytes = await DownloadArtworkBytesAsync(artworkUrl, cancellationToken);
                if (bytes != null && bytes.Length > 0)
                {
                    if (sCache.Count >= MAX_CACHE_ENTRIES)
                    {
                        sCache.Clear();
                    }

                    sCache[cacheKey] = bytes;
                    return bytes;
                }
            }
            catch (OperationCanceledException)
            {
                // Track changed or controller stopped
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, "Error fetching online artwork from Apple Music / iTunes Search API");
            }

            return null;
        }

        private static async Task<string> SearchArtworkUrlAsync(
            string term,
            string entity,
            string attribute,
            string country,
            string expectedArtist,
            string expectedAlbum,
            string expectedName,
            int expectedDurationSec,
            uint expectedTrackNumber,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(term))
            {
                return null;
            }

            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&media=music&entity={entity}&country={country}&limit=25";
            if (!string.IsNullOrEmpty(attribute))
            {
                url += $"&attribute={attribute}";
            }

            using var response = await sHttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var normExpectedName = Normalize(expectedName);
            var normCoreExpectedName = Normalize(StripFeatured(expectedName));
            var normExpectedArtist = Normalize(expectedArtist);
            var normPrimaryArtist = Normalize(ExtractPrimaryArtist(expectedArtist));
            var normExpectedAlbum = Normalize(expectedAlbum);
            var normCoreExpectedAlbum = Normalize(StripAlbumNoise(expectedAlbum));

            string bestUrl = null;
            int bestScore = 0;

            foreach (var item in results.EnumerateArray())
            {
                var artUrl = GetString(item, "artworkUrl100") ?? GetString(item, "artworkUrl60");
                if (string.IsNullOrEmpty(artUrl))
                {
                    continue;
                }

                var resTrack = GetString(item, "trackName");
                var resArtist = GetString(item, "artistName");
                var resAlbum = GetString(item, "collectionName");

                int artistScore = ScoreArtist(normExpectedArtist, normPrimaryArtist, resArtist);
                int albumScore = ScoreText(normExpectedAlbum, normCoreExpectedAlbum, resAlbum, StripAlbumNoise(resAlbum), exactWeight: 40, coreWeight: 35, partialWeight: 20);

                if (entity == "album")
                {
                    // For album fallback, require both strong album match and artist match (if artist known)
                    if (albumScore < 35 || (!string.IsNullOrEmpty(normExpectedArtist) && artistScore < 30))
                    {
                        continue;
                    }

                    int score = albumScore + artistScore;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestUrl = artUrl;
                    }
                }
                else
                {
                    int titleScore = ScoreText(normExpectedName, normCoreExpectedName, resTrack, StripFeatured(resTrack), exactWeight: 60, coreWeight: 50, partialWeight: 25);

                    // Reject mismatched titles or mismatched artists so we never return wrong covers
                    if (titleScore <= 0)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(normExpectedArtist) && artistScore <= 0)
                    {
                        continue;
                    }

                    int score = titleScore + artistScore + albumScore;

                    // Duration verification (eliminates covers, live versions, radio edits, wrong remixes)
                    if (expectedDurationSec > 0 && item.TryGetProperty("trackTimeMillis", out var durProp) && durProp.TryGetInt64(out var trackTimeMs))
                    {
                        var diffSec = Math.Abs((trackTimeMs / 1000.0) - expectedDurationSec);
                        if (diffSec <= 2.5)
                        {
                            score += 25;
                        }
                        else if (diffSec <= 6.0)
                        {
                            score += 10;
                        }
                        else if (diffSec > 30.0)
                        {
                            score -= 20;
                        }
                    }

                    // Track number tie-breaker (distinguishes Single vs Album vs Compilation)
                    if (expectedTrackNumber > 0 && item.TryGetProperty("trackNumber", out var numProp) && numProp.TryGetInt32(out var resTrackNum))
                    {
                        if (resTrackNum == expectedTrackNumber)
                        {
                            score += 10;
                        }
                    }

                    int minScore = !string.IsNullOrEmpty(normExpectedArtist) ? 75 : 50;
                    if (score >= minScore && score > bestScore)
                    {
                        bestScore = score;
                        bestUrl = artUrl;
                    }
                }
            }

            return bestUrl;
        }

        private static async Task<string> SearchAppleMusicWebArtworkUrlAsync(
            string region,
            string searchTerm,
            string expectedArtist,
            string expectedAlbum,
            string expectedName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(searchTerm))
            {
                return null;
            }

            try
            {
                var regionSlug = string.IsNullOrWhiteSpace(region) ? "us" : region.ToLowerInvariant();
                var url = $"https://music.apple.com/{regionSlug}/search?term={Uri.EscapeDataString(searchTerm)}";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");

                using var response = await sHttpClient.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var html = await response.Content.ReadAsStringAsync(cancellationToken);
                if (string.IsNullOrEmpty(html))
                {
                    return null;
                }

                var match = SerializedServerDataRegex().Match(html);
                if (!match.Success)
                {
                    return null;
                }

                var json = match.Groups["json"].Value;
                if (string.IsNullOrWhiteSpace(json))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(json);

                var normExpectedName = Normalize(expectedName);
                var normCoreExpectedName = Normalize(StripFeatured(expectedName));
                var normExpectedArtist = Normalize(expectedArtist);
                var normPrimaryArtist = Normalize(ExtractPrimaryArtist(expectedArtist));
                var normExpectedAlbum = Normalize(expectedAlbum);
                var normCoreExpectedAlbum = Normalize(StripAlbumNoise(expectedAlbum));

                string bestUrl = null;
                int bestScore = 0;

                WalkAppleMusicJson(
                    doc.RootElement,
                    normExpectedName,
                    normCoreExpectedName,
                    normExpectedArtist,
                    normPrimaryArtist,
                    normExpectedAlbum,
                    normCoreExpectedAlbum,
                    ref bestUrl,
                    ref bestScore);

                return bestUrl;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, "Error searching Apple Music web page for artwork");
                return null;
            }
        }

        private static void WalkAppleMusicJson(
            JsonElement element,
            string normExpectedName,
            string normCoreExpectedName,
            string normExpectedArtist,
            string normPrimaryArtist,
            string normExpectedAlbum,
            string normCoreExpectedAlbum,
            ref string bestUrl,
            ref int bestScore)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    WalkAppleMusicJson(
                        item,
                        normExpectedName,
                        normCoreExpectedName,
                        normExpectedArtist,
                        normPrimaryArtist,
                        normExpectedAlbum,
                        normCoreExpectedAlbum,
                        ref bestUrl,
                        ref bestScore);
                }
                return;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (TryExtractAppleMusicArtworkUrl(element, out var artworkUrl))
            {
                var candidateTitle = ExtractAppleMusicTitle(element);
                var candidateSubtitles = ExtractAppleMusicSubtitles(element);
                var kind = ExtractAppleMusicKind(element);

                int titleScore = ScoreText(
                    normExpectedName,
                    normCoreExpectedName,
                    candidateTitle,
                    StripFeatured(candidateTitle),
                    exactWeight: 60,
                    coreWeight: 50,
                    partialWeight: 25);

                int albumAsTitleScore = ScoreText(
                    normExpectedAlbum,
                    normCoreExpectedAlbum,
                    candidateTitle,
                    StripAlbumNoise(candidateTitle),
                    exactWeight: 45,
                    coreWeight: 38,
                    partialWeight: 20);

                int artistScore = 0;
                int albumScore = 0;

                foreach (var sub in candidateSubtitles)
                {
                    // Apple Music search subtitles often look like "Song · Artist" or "Album · Artist"
                    var cleanedSub = StripAppleMusicKindPrefix(sub);

                    artistScore = Math.Max(artistScore, ScoreArtist(normExpectedArtist, normPrimaryArtist, cleanedSub));
                    albumScore = Math.Max(albumScore, ScoreText(
                        normExpectedAlbum,
                        normCoreExpectedAlbum,
                        cleanedSub,
                        StripAlbumNoise(cleanedSub),
                        exactWeight: 35,
                        coreWeight: 30,
                        partialWeight: 15));
                }

                // Prefer song/album lockups over artist headshots or unrelated playlists
                int kindBonus = kind switch
                {
                    "song" => 15,
                    "album" => 5,
                    "artist" => -25,
                    _ => 0
                };

                bool artistMatches = string.IsNullOrEmpty(normExpectedArtist) || artistScore > 0;

                if (artistMatches)
                {
                    int score = 0;

                    if (titleScore > 0)
                    {
                        score = titleScore + artistScore + albumScore + kindBonus;
                    }
                    else if (albumAsTitleScore >= 35 && (string.IsNullOrEmpty(normExpectedArtist) || artistScore >= 30))
                    {
                        score = albumAsTitleScore + artistScore + kindBonus;
                    }

                    int minScore = !string.IsNullOrEmpty(normExpectedArtist) ? 75 : 50;
                    if (score >= minScore && score > bestScore)
                    {
                        bestScore = score;
                        bestUrl = artworkUrl;
                    }
                }
            }

            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    WalkAppleMusicJson(
                        prop.Value,
                        normExpectedName,
                        normCoreExpectedName,
                        normExpectedArtist,
                        normPrimaryArtist,
                        normExpectedAlbum,
                        normCoreExpectedAlbum,
                        ref bestUrl,
                        ref bestScore);
                }
            }
        }

        private static bool TryExtractAppleMusicArtworkUrl(JsonElement obj, out string resolvedUrl)
        {
            resolvedUrl = null;

            if (!obj.TryGetProperty("artwork", out var artwork) || artwork.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string template = null;
            if (artwork.TryGetProperty("dictionary", out var dict) && dict.ValueKind == JsonValueKind.Object)
            {
                template = GetString(dict, "url");
            }

            template ??= GetString(artwork, "template") ?? GetString(artwork, "url");

            if (string.IsNullOrWhiteSpace(template) || !template.Contains("mzstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            resolvedUrl = ResolveArtworkUrl(template, 600);
            return !string.IsNullOrEmpty(resolvedUrl);
        }

        private static string ExtractAppleMusicTitle(JsonElement obj)
        {
            var title = GetString(obj, "title") ?? GetString(obj, "name");
            if (!string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            if (obj.TryGetProperty("titleLinks", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in links.EnumerateArray())
                {
                    var linkTitle = GetString(link, "title");
                    if (!string.IsNullOrWhiteSpace(linkTitle))
                    {
                        return linkTitle;
                    }
                }
            }

            return null;
        }

        private static List<string> ExtractAppleMusicSubtitles(JsonElement obj)
        {
            var list = new List<string>(4);

            void AddIfPresent(string value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    list.Add(value);
                }
            }

            AddIfPresent(GetString(obj, "subtitle"));
            AddIfPresent(GetString(obj, "artistName"));
            AddIfPresent(GetString(obj, "collectionName"));

            foreach (var linkProp in new[] { "subtitleLinks", "tertiaryLinks" })
            {
                if (obj.TryGetProperty(linkProp, out var links) && links.ValueKind == JsonValueKind.Array)
                {
                    foreach (var link in links.EnumerateArray())
                    {
                        AddIfPresent(GetString(link, "title"));
                    }
                }
            }

            return list;
        }

        private static string ExtractAppleMusicKind(JsonElement obj)
        {
            if (obj.TryGetProperty("contentDescriptor", out var desc) && desc.ValueKind == JsonValueKind.Object)
            {
                var kind = GetString(desc, "kind");
                if (!string.IsNullOrWhiteSpace(kind))
                {
                    return kind.ToLowerInvariant();
                }
            }

            var itemKind = GetString(obj, "itemKind") ?? GetString(obj, "type");
            return itemKind?.ToLowerInvariant();
        }

        private static string StripAppleMusicKindPrefix(string subtitle)
        {
            if (string.IsNullOrWhiteSpace(subtitle))
            {
                return subtitle;
            }

            // Strip prefixes like "Song · ", "Album · ", "Single · ", "EP · "
            var dotIdx = subtitle.IndexOf('·');
            if (dotIdx > 0 && dotIdx < 20 && dotIdx + 1 < subtitle.Length)
            {
                return subtitle[(dotIdx + 1)..].Trim();
            }

            return subtitle;
        }

        private static string ResolveArtworkUrl(string templateOrUrl, int size)
        {
            if (string.IsNullOrWhiteSpace(templateOrUrl))
            {
                return null;
            }

            var resolved = templateOrUrl
                .Replace("{w}", size.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
                .Replace("{h}", size.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
                .Replace("{c}", "bb", StringComparison.OrdinalIgnoreCase)
                .Replace("{f}", "jpg", StringComparison.OrdinalIgnoreCase)
                .Replace("-{q}", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("{q}", "90", StringComparison.OrdinalIgnoreCase);

            // If it already has a concrete size suffix (e.g. /100x100bb.jpg), upgrade to the requested size
            resolved = MzStaticSizeSuffixRegex().Replace(resolved, $"/{size}x{size}bb.jpg");

            return resolved;
        }

        private static async Task<byte[]> DownloadArtworkBytesAsync(string artworkUrl, CancellationToken cancellationToken)
        {
            var highResUrl = ResolveArtworkUrl(artworkUrl, 600);

            if (!string.IsNullOrEmpty(highResUrl) && !string.Equals(highResUrl, artworkUrl, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var hiResResp = await sHttpClient.GetAsync(highResUrl, cancellationToken);
                    if (hiResResp.IsSuccessStatusCode)
                    {
                        var bytes = await hiResResp.Content.ReadAsByteArrayAsync(cancellationToken);
                        if (bytes.Length > 0)
                        {
                            return bytes;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fall back to original URL
                }
            }

            using var resp = await sHttpClient.GetAsync(artworkUrl, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        private static string GetString(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }

        private static int ScoreText(
            string normExpected,
            string normCoreExpected,
            string rawCandidate,
            string coreCandidate,
            int exactWeight,
            int coreWeight,
            int partialWeight)
        {
            if (string.IsNullOrEmpty(normExpected) || string.IsNullOrWhiteSpace(rawCandidate))
            {
                return 0;
            }

            var normCandidate = Normalize(rawCandidate);
            if (string.IsNullOrEmpty(normCandidate))
            {
                return 0;
            }

            if (normExpected == normCandidate)
            {
                return exactWeight;
            }

            var normCoreCandidate = Normalize(coreCandidate);
            if (!string.IsNullOrEmpty(normCoreExpected) && normCoreExpected == normCoreCandidate)
            {
                return coreWeight;
            }

            if (!string.IsNullOrEmpty(normCoreExpected) && !string.IsNullOrEmpty(normCoreCandidate) &&
                (normCoreCandidate.Contains(normCoreExpected, StringComparison.Ordinal) ||
                 normCoreExpected.Contains(normCoreCandidate, StringComparison.Ordinal)))
            {
                return partialWeight;
            }

            return 0;
        }

        private static int ScoreArtist(string normExpectedArtist, string normPrimaryArtist, string rawCandidateArtist)
        {
            if (string.IsNullOrEmpty(normExpectedArtist) || string.IsNullOrWhiteSpace(rawCandidateArtist))
            {
                return 0;
            }

            var normCandidate = Normalize(rawCandidateArtist);
            if (string.IsNullOrEmpty(normCandidate))
            {
                return 0;
            }

            if (normExpectedArtist == normCandidate)
            {
                return 50;
            }

            var normCandidatePrimary = Normalize(ExtractPrimaryArtist(rawCandidateArtist));
            if (!string.IsNullOrEmpty(normPrimaryArtist) && normPrimaryArtist == normCandidatePrimary)
            {
                return 40;
            }

            if (normCandidate.Contains(normExpectedArtist, StringComparison.Ordinal) ||
                normExpectedArtist.Contains(normCandidate, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(normPrimaryArtist) && normCandidate.Contains(normPrimaryArtist, StringComparison.Ordinal)))
            {
                return 30;
            }

            return 0;
        }

        private static string StripFeatured(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var stripped = FeaturedParentheticalRegex().Replace(text, string.Empty);
            stripped = FeaturedSuffixRegex().Replace(stripped, string.Empty);
            return stripped.Trim();
        }

        private static string StripAlbumNoise(string album)
        {
            if (string.IsNullOrWhiteSpace(album))
            {
                return string.Empty;
            }

            var stripped = AlbumTypeSuffixRegex().Replace(album, string.Empty);
            stripped = AlbumEditionRegex().Replace(stripped, string.Empty);
            return stripped.Trim();
        }

        private static string ExtractPrimaryArtist(string artist)
        {
            if (string.IsNullOrWhiteSpace(artist))
            {
                return string.Empty;
            }

            var cleaned = StripFeatured(artist);

            // Split on common multi-artist delimiters (&, comma) to get the primary artist name for search
            var splitIdx = cleaned.IndexOfAny([',', '&', ';']);
            if (splitIdx > 1)
            {
                var first = cleaned[..splitIdx].Trim();
                // Keep well-known "&" band names if the left side is very short or just use it when reasonable
                if (first.Length >= 2)
                {
                    return first;
                }
            }

            return cleaned;
        }

        private static string Normalize(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return string.Empty;
            }

            var decomposed = input.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            bool lastWasSpace = true;

            foreach (var ch in decomposed)
            {
                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (cat == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastWasSpace = false;
                }
                else if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }

            return sb.ToString().Trim();
        }
    }
}
