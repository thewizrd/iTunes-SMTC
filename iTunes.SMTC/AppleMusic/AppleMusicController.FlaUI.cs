using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Utils;
using System.Diagnostics;
using System.Runtime.InteropServices;

#if DEBUG || UNPACKAGEDDEBUG
using System.Text;
#endif
using Windows.Media;
using Windows.Storage.Streams;
using Button = FlaUI.Core.AutomationElements.Button;

namespace iTunes.SMTC.AppleMusic
{
    public partial class AppleMusicController
    {
        private const int COR_E_TIMEOUT = unchecked((int)0x80131505);

        private readonly object _flaUiLock = new();
        private UIA3Automation _flaUiAutomation;
        private AutomationElement _cachedTransportBar;
        private IntPtr _cachedTransportBarHwnd;
        private string _cachedTransportBarWindowName;
        private DateTime _flaUiBackoffUntil = DateTime.MinValue;

        internal enum AppleMusicControlButtons
        {
            Shuffle,
            SkipBack,
            PlayPauseStop,
            SkipForward,
            Repeat
        }

        private UIA3Automation GetOrCreateAutomation()
        {
            return _flaUiAutomation ??= AMWindow.CreateAutomation();
        }

        private void ClearTransportBarCache()
        {
            _cachedTransportBar = null;
            _cachedTransportBarHwnd = IntPtr.Zero;
            _cachedTransportBarWindowName = null;
        }

        private void ResetAutomation()
        {
            ClearTransportBarCache();

            try
            {
                _flaUiAutomation?.Dispose();
            }
            catch { }

            _flaUiAutomation = null;
        }

        private void StopFlaUI()
        {
            if (Monitor.TryEnter(_flaUiLock, 2000))
            {
                try
                {
                    ResetAutomation();
                }
                finally
                {
                    Monitor.Exit(_flaUiLock);
                }
            }
            else
            {
                ResetAutomation();
            }
        }

        private AutomationElement GetCachedOrDiscoverTransportBar(
            UIA3Automation automation,
            IntPtr hwnd,
            Window window,
            string windowName,
            bool isMiniPlayer,
            out List<AutomationElement> discoveredMatches)
        {
            discoveredMatches = null;

            if (_cachedTransportBar != null &&
                _cachedTransportBarHwnd == hwnd &&
                _cachedTransportBarWindowName == windowName)
            {
                return _cachedTransportBar;
            }

            ClearTransportBarCache();

            // Main Window Content
            var content = window.FindFirstChild(cf => cf.ByClassName("Microsoft.UI.Content.DesktopChildSiteBridge"));
            if (content == null)
            {
                // Window is available but may be offscreen or on another virtual desktop
                return null;
            }

            if (isMiniPlayer)
            {
                _cachedTransportBar = content;
                _cachedTransportBarHwnd = hwnd;
                _cachedTransportBarWindowName = windowName;
                return content;
            }

            var transportBar = DiscoverTransportBar(automation, content, out discoveredMatches);
            if (transportBar != null && !ReferenceEquals(transportBar, content))
            {
                _cachedTransportBar = transportBar;
                _cachedTransportBarHwnd = hwnd;
                _cachedTransportBarWindowName = windowName;
                return transportBar;
            }

            return null;
        }

        private static bool ShouldSkipSubtree(ControlType controlType, string className)
        {
            switch (controlType)
            {
                case ControlType.List:
                case ControlType.ListItem:
                case ControlType.DataGrid:
                case ControlType.DataItem:
                case ControlType.Table:
                case ControlType.Tree:
                case ControlType.TreeItem:
                case ControlType.Document:
                case ControlType.Menu:
                case ControlType.MenuBar:
                case ControlType.MenuItem:
                case ControlType.ComboBox:
                case ControlType.ScrollBar:
                case ControlType.ToolTip:
                case ControlType.Image:
                case ControlType.Text:
                case ControlType.Edit:
                case ControlType.Slider:
                case ControlType.Hyperlink:
                case ControlType.CheckBox:
                case ControlType.RadioButton:
                case ControlType.Separator:
                case ControlType.Thumb:
                case ControlType.ProgressBar:
                    return true;
            }

            if (!string.IsNullOrEmpty(className))
            {
                if (className.Contains("ListView", StringComparison.Ordinal) ||
                    className.Contains("GridView", StringComparison.Ordinal) ||
                    className.Contains("ItemsRepeater", StringComparison.Ordinal) ||
                    className.Contains("WebView", StringComparison.Ordinal) ||
                    className.Contains("FlipView", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static AutomationElement FindLowestCommonAncestor(
            AutomationElement a,
            AutomationElement b,
            Dictionary<AutomationElement, AutomationElement> parentMap)
        {
            var ancestors = new HashSet<AutomationElement>(ReferenceEqualityComparer.Instance);
            var curr = a;
            while (curr != null)
            {
                ancestors.Add(curr);
                parentMap.TryGetValue(curr, out curr);
            }

            curr = b;
            while (curr != null)
            {
                if (ancestors.Contains(curr))
                {
                    return curr;
                }
                parentMap.TryGetValue(curr, out curr);
            }

            return null;
        }

        /// <summary>
        /// Walks the layout containers of Apple Music breadth-first while pruning large list/grid
        /// subtrees so we locate the compact transport bar container without scanning thousands of
        /// library/playlist elements.
        /// </summary>
        private static AutomationElement DiscoverTransportBar(
            UIA3Automation automation,
            AutomationElement content,
            out List<AutomationElement> matches)
        {
            matches = new List<AutomationElement>(10);

            const int maxDepth = 16;
            const int maxVisitedContainers = 200;
            const int maxDirectChildren = 40;

            var parentMap = new Dictionary<AutomationElement, AutomationElement>(ReferenceEqualityComparer.Instance);
            var queue = new Queue<(AutomationElement Element, int Depth)>();
            queue.Enqueue((content, 0));

            AutomationElement leftAnchor = null;
            AutomationElement rightOrCenterAnchor = null;
            int visitedContainers = 0;

            var cacheRequest = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full
            };
            cacheRequest.Add(automation.PropertyLibrary.Element.AutomationId);
            cacheRequest.Add(automation.PropertyLibrary.Element.ClassName);
            cacheRequest.Add(automation.PropertyLibrary.Element.Name);
            cacheRequest.Add(automation.PropertyLibrary.Element.ControlType);

            using (cacheRequest.Activate())
            {
                while (queue.Count > 0 && visitedContainers < maxVisitedContainers)
                {
                    var (current, depth) = queue.Dequeue();
                    visitedContainers++;

                    AutomationElement[] children;
                    try
                    {
                        children = current.FindAllChildren();
                    }
                    catch
                    {
                        continue;
                    }

                    if (children == null || children.Length == 0 || children.Length > maxDirectChildren)
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        parentMap[child] = current;

                        var autoId = child.Properties.AutomationId.ValueOrDefault;
                        var className = child.Properties.ClassName.ValueOrDefault;
                        var controlType = child.Properties.ControlType.ValueOrDefault;
                        var isMatchedTarget = false;

                        switch (autoId)
                        {
                            case "ShuffleButton":
                            case "TransportControl_SkipBack":
                            case "TransportControl_PlayPauseStop":
                            case "TransportControl_SkipForward":
                            case "RepeatButton":
                                matches.Add(child);
                                leftAnchor ??= child;
                                isMatchedTarget = true;
                                break;
                            case "VolumeButton":
                                rightOrCenterAnchor = child;
                                isMatchedTarget = true;
                                break;
                            case "LCDScrubber":
                            case "Scrubber":
                                matches.Add(child);
                                rightOrCenterAnchor ??= child;
                                isMatchedTarget = true;
                                break;
                            case "ScrollingText":
                                if (className == "TextBlock")
                                {
                                    matches.Add(child);
                                    rightOrCenterAnchor ??= child;
                                    isMatchedTarget = true;
                                }
                                break;
                            default:
                                if (child.Properties.Name.ValueOrDefault == "LIVE")
                                {
                                    matches.Add(child);
                                    rightOrCenterAnchor ??= child;
                                    isMatchedTarget = true;
                                }
                                break;
                        }

                        if (!isMatchedTarget && depth < maxDepth && !ShouldSkipSubtree(controlType, className))
                        {
                            queue.Enqueue((child, depth + 1));
                        }
                    }

                    if (leftAnchor != null && rightOrCenterAnchor != null)
                    {
                        var lca = FindLowestCommonAncestor(leftAnchor, rightOrCenterAnchor, parentMap);
                        if (lca != null && !ReferenceEquals(lca, content))
                        {
                            return lca;
                        }
                    }
                }
            }

            if (leftAnchor != null && rightOrCenterAnchor != null)
            {
                return FindLowestCommonAncestor(leftAnchor, rightOrCenterAnchor, parentMap);
            }

            return null;
        }

        private static AutomationElement[] QueryTransportBarElements(
            UIA3Automation automation,
            AutomationElement transportBar,
            bool isMiniPlayer)
        {
            var cf = automation.ConditionFactory;

            ConditionBase query = cf.ByAutomationId("ShuffleButton")
                .Or(cf.ByAutomationId("TransportControl_SkipBack"))
                .Or(cf.ByAutomationId("TransportControl_PlayPauseStop"))
                .Or(cf.ByAutomationId("TransportControl_SkipForward"))
                .Or(cf.ByAutomationId("RepeatButton"))
                .Or(cf.ByAutomationId("ScrollingText").And(cf.ByClassName("TextBlock")))
                .Or(cf.ByAutomationId("LCDScrubber"))
                .Or(cf.ByName("LIVE"));

            if (isMiniPlayer)
            {
                query = query.Or(cf.ByAutomationId("Scrubber"));
            }

            return transportBar.FindAllDescendants(query);
        }

        private AMPlayerInfo GetAMPlayerInfo(bool skipIfBusy = false)
        {
            if (skipIfBusy && DateTime.UtcNow < _flaUiBackoffUntil)
            {
                return null;
            }

            var lockTaken = skipIfBusy
                ? Monitor.TryEnter(_flaUiLock)
                : Monitor.TryEnter(_flaUiLock, 1000);

            if (!lockTaken)
            {
                return null;
            }

            try
            {
                var automation = GetOrCreateAutomation();

                // Poll for Apple Music window
                var app = AMWindow.GetWindow(automation);
                var window = app.Window;

                if (window == null)
                {
                    ClearTransportBarCache();
                    return null;
                }

                var windowName = window.Properties.Name.ValueOrDefault;
                var isMiniPlayer = IsMiniPlayer(windowName);

                var usedCache = _cachedTransportBar != null &&
                    _cachedTransportBarHwnd == app.WindowHandle &&
                    _cachedTransportBarWindowName == windowName;

                var transportBar = GetCachedOrDiscoverTransportBar(
                    automation,
                    app.WindowHandle,
                    window,
                    windowName,
                    isMiniPlayer,
                    out var discoveredMatches);

                IEnumerable<AutomationElement> matchedElements = null;

                if (transportBar != null)
                {
                    try
                    {
                        matchedElements = QueryTransportBarElements(automation, transportBar, isMiniPlayer);
                    }
                    catch when (usedCache)
                    {
                        // Cached transport bar became stale; clear and rediscover once
                        ClearTransportBarCache();
                        transportBar = GetCachedOrDiscoverTransportBar(
                            automation,
                            app.WindowHandle,
                            window,
                            windowName,
                            isMiniPlayer,
                            out discoveredMatches);

                        matchedElements = transportBar != null
                            ? QueryTransportBarElements(automation, transportBar, isMiniPlayer)
                            : discoveredMatches;
                    }

                    if (usedCache && (matchedElements == null || !matchedElements.Any()))
                    {
                        ClearTransportBarCache();
                        transportBar = GetCachedOrDiscoverTransportBar(
                            automation,
                            app.WindowHandle,
                            window,
                            windowName,
                            isMiniPlayer,
                            out discoveredMatches);

                        matchedElements = transportBar != null
                            ? QueryTransportBarElements(automation, transportBar, isMiniPlayer)
                            : discoveredMatches;
                    }
                }
                else if (discoveredMatches?.Count > 0)
                {
                    matchedElements = discoveredMatches;
                }
                else
                {
                    return null;
                }

                ToggleButton shuffleBtn = null;
                Button skipBackBtn = null;
                Button playPauseStopBtn = null;
                Button skipFwdBtn = null;
                Button repeatBtn = null;
                Slider progressSlider = null;
                List<AutomationElement> mediaTextDetails = null;
                bool isLive = false;

                if (matchedElements != null)
                {
                    foreach (var el in matchedElements)
                    {
                        var autoId = el.Properties.AutomationId.ValueOrDefault;

                        switch (autoId)
                        {
                            case "ShuffleButton":
                                shuffleBtn ??= el.AsToggleButton();
                                break;
                            case "TransportControl_SkipBack":
                                skipBackBtn ??= el.AsButton();
                                break;
                            case "TransportControl_PlayPauseStop":
                                playPauseStopBtn ??= el.AsButton();
                                break;
                            case "TransportControl_SkipForward":
                                skipFwdBtn ??= el.AsButton();
                                break;
                            case "RepeatButton":
                                repeatBtn ??= el.AsButton();
                                break;
                            case "ScrollingText":
                                if (el.Properties.ClassName.ValueOrDefault == "TextBlock")
                                {
                                    mediaTextDetails ??= new List<AutomationElement>(2);
                                    mediaTextDetails.Add(el);
                                }
                                break;
                            case "LCDScrubber":
                                progressSlider ??= el.AsSlider();
                                break;
                            case "Scrubber" when isMiniPlayer:
                                progressSlider ??= el.AsSlider();
                                break;
                            default:
                                if (!isLive && el.Properties.Name.ValueOrDefault == "LIVE")
                                {
                                    isLive = true;
                                }
                                break;
                        }
                    }
                }

                var info = new AMPlayerInfo();

                if (mediaTextDetails?.Count == 2)
                {
                    var artistAlbumTitles = mediaTextDetails[1].Properties.Name.ValueOrDefault?.Split(" — ");

                    info.TrackData = new TrackMetadata()
                    {
                        Name = mediaTextDetails[0].Properties.Name.ValueOrDefault,
                        Artist = artistAlbumTitles?.FirstOrDefault(),
                        Album = artistAlbumTitles?.ElementAtOrDefault(1)
                    };
                }

                info.ShuffleEnabled = shuffleBtn != null && shuffleBtn.IsAvailable && shuffleBtn.IsEnabled && shuffleBtn.ToggleState == FlaUI.Core.Definitions.ToggleState.On;

                info.SkipBackEnabled = skipBackBtn != null && skipBackBtn.IsAvailable && skipBackBtn.IsEnabled;

                if (playPauseStopBtn != null && playPauseStopBtn.IsAvailable && playPauseStopBtn.IsEnabled)
                {
                    var playPauseName = playPauseStopBtn.Properties.Name.ValueOrDefault;
                    info.IsPlaying = (playPauseName == "Pause" || playPauseName == "Stop");
                    info.PlayPauseStopButtonState = playPauseName switch
                    {
                        "Play" => PlayPauseStopButtonState.Play,
                        "Pause" => PlayPauseStopButtonState.Pause,
                        "Stop" => PlayPauseStopButtonState.Stop,
                        _ => PlayPauseStopButtonState.Unknown,
                    };
                }
                else
                {
                    info.IsPlaying = false;
                    info.PlayPauseStopButtonState = PlayPauseStopButtonState.Unknown;
                }

                info.SkipForwardEnabled = skipFwdBtn != null && skipFwdBtn.IsAvailable && skipFwdBtn.IsEnabled;

                info.RepeatMode = GetRepeatButtonState(repeatBtn);

                // Track Duration info
                if (progressSlider != null)
                {
                    info.SeekEnabled = progressSlider.IsAvailable && progressSlider.IsEnabled;

                    // Grab duration from slider (in seconds)
                    if (info.TrackData != null)
                        info.TrackData.Duration = (int)progressSlider.Maximum;
                    info.TrackProgress = (int)progressSlider.Value;
                }
                else
                {
                    info.SeekEnabled = false;
                }

                if (isLive)
                {
                    info.IsRadio = true;
                }

                info.VolumeState = _currentVolume;
                return info;
            }
            catch (InvalidComObjectException)
            {
                ResetAutomation();
                return null;
            }
            catch (COMException comEx) when (comEx.HResult == COR_E_TIMEOUT)
            {
                ClearTransportBarCache();
                _flaUiBackoffUntil = DateTime.UtcNow.AddSeconds(5);
                return null;
            }
            catch (Exception)
            {
                // may occur if window is no longer available or not responsive
                ClearTransportBarCache();
                return null;
            }
            finally
            {
                Monitor.Exit(_flaUiLock);
            }
        }

        /*
        private static TimeSpan ParseTime(string duration)
        {
            // Time formats: x:xx; x:xx:xx
            var separatorCount = duration.Count(c => c == ':');
            var negate = duration.StartsWith("-");
            if (negate) duration = duration.Substring(1);

            TimeSpan ts;

            if (separatorCount == 1)
            {
                // m:ss
                ts = TimeSpan.ParseExact(duration, "m\\:ss", CultureInfo.InvariantCulture);
            }
            else if (separatorCount == 2)
            {
                // h:mm:ss
                if (duration.StartsWith("-"))
                {
                    ts = TimeSpan.ParseExact(duration, "h\\:mm\\:ss", CultureInfo.InvariantCulture);
                }
                else
                {
                    ts = TimeSpan.ParseExact(duration, "h\\:mm\\:ss", CultureInfo.InvariantCulture);
                }
            }
            else
            {
                ts = TimeSpan.Zero;
            }

            if (negate)
                return ts.Negate();

            return ts;
        }
        */

        private void UpdateSMTCDisplay(AMPlayerInfo info)
        {
            if (info != null)
            {
                var playerStateChanged = (_systemMediaTransportControls.ShuffleEnabled != info.ShuffleEnabled) ||
                    (_systemMediaTransportControls.AutoRepeatMode != info.RepeatMode) ||
                    (_systemMediaTransportControls.IsPreviousEnabled != info.SkipBackEnabled) ||
                    (_systemMediaTransportControls.IsNextEnabled != info.SkipForwardEnabled);

                _systemMediaTransportControls.PlaybackStatus = info.IsPlaying ? MediaPlaybackStatus.Playing : (!string.IsNullOrEmpty(info.TrackData?.Name) ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Closed);
                _systemMediaTransportControls.IsEnabled = !string.IsNullOrEmpty(info?.TrackData?.Name);

                _systemMediaTransportControls.ShuffleEnabled = info.ShuffleEnabled;
                _systemMediaTransportControls.AutoRepeatMode = info.RepeatMode;

                _systemMediaTransportControls.IsPreviousEnabled = info.SkipBackEnabled;
                _systemMediaTransportControls.IsNextEnabled = info.SkipForwardEnabled;

                _systemMediaTransportControls.IsPauseEnabled = true;
                _systemMediaTransportControls.IsPlayEnabled = true;
                _systemMediaTransportControls.IsStopEnabled = true;

                var prevTrack = _currentTrack;
                var trackChanged = _currentTrack == null || !Equals(info.TrackData, _currentTrack);
                var volumeChanged = !Equals(info.VolumeState, _currentVolume);

                if (trackChanged)
                {
                    _currentTrack = info.TrackData;

                    SystemMediaTransportControlsDisplayUpdater updater = _systemMediaTransportControls.DisplayUpdater;
                    updater.ClearAll();

                    if (!string.IsNullOrEmpty(info?.TrackData?.Name))
                    {
                        updater.Type = MediaPlaybackType.Music;
                        updater.MusicProperties.Title = info.TrackData.Name;
                        updater.MusicProperties.Artist = info.TrackData.Artist;
                        updater.MusicProperties.AlbumTitle = info.TrackData.Album;
                        _metadataEmpty = false;

                        // Update artwork
                        if (info.TrackData.Artwork is byte[] buf)
                        {
                            ResetArtworkToken();
                            var token = artworkCts.Token;

                            var artworkTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _currentArtworkSaveOperation = artworkTask.Task;

                            var enqueued = ArtworkDispatcher.TryEnqueue(async () =>
                            {
                                try
                                {
                                    if (token.IsCancellationRequested) return;

                                    var bytes = await SaveArtworkBytes(buf);

                                    if (token.IsCancellationRequested) return;

                                    updater.Thumbnail = await CreateThumbnailFromBytesAsync(bytes);
                                    updater.Update();

                                    if (token.IsCancellationRequested) return;

                                    if (ArtworkChanged?.HasListeners() == true)
                                    {
                                        ArtworkChanged?.Invoke(this, new ArtworkModel { Artwork = bytes });
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(TAG, ex, "Error updating artwork from buffer");
                                    try { await SaveArtworkBytes(null); } catch { }
                                }
                                finally
                                {
                                    artworkTask.TrySetResult(true);
                                }
                            });

                            if (!enqueued) artworkTask.TrySetResult(true);
                        }
                        else if (UseMediaSession && MediaPlaybackSource != null)
                        {
                            ResetArtworkToken();
                            var token = artworkCts.Token;

                            var artworkTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _currentArtworkSaveOperation = artworkTask.Task;

                            var source = MediaPlaybackSource;
                            var enqueued = ArtworkDispatcher.TryEnqueue(async () =>
                            {
                                try
                                {
                                    if (token.IsCancellationRequested) return;

                                    using var stream = source?.GetThumbnailStream();
                                    var bytes = await SaveArtwork(stream);

                                    if (token.IsCancellationRequested) return;

                                    if (bytes != null && bytes.Length > 0)
                                    {
                                        updater.Thumbnail = await CreateThumbnailFromBytesAsync(bytes);
                                        updater.Update();

                                        if (info.TrackData != null)
                                        {
                                            info.TrackData.Artwork = bytes;
                                        }

                                        if (token.IsCancellationRequested) return;

                                        if (ArtworkChanged?.HasListeners() == true)
                                        {
                                            ArtworkChanged?.Invoke(this, new ArtworkModel { Artwork = bytes });
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(TAG, ex, "Error updating artwork from media session");
                                }
                                finally
                                {
                                    artworkTask.TrySetResult(true);
                                }
                            });

                            if (!enqueued) artworkTask.TrySetResult(true);
                        }
                        else
                        {
                            ResetArtworkToken();
                            var token = artworkCts.Token;

                            var artworkTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _currentArtworkSaveOperation = artworkTask.Task;

                            var enqueued = ArtworkDispatcher.TryEnqueue(async () =>
                            {
                                try
                                {
                                    if (token.IsCancellationRequested) return;

                                    var bytes = await SaveArtworkBytes(null);
                                    if (token.IsCancellationRequested) return;

                                    updater.Thumbnail = await CreateThumbnailFromBytesAsync(bytes);
                                    updater.Update();
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(TAG, ex, "Error clearing artwork");
                                }
                                finally
                                {
                                    artworkTask.TrySetResult(true);
                                }
                            });

                            if (!enqueued) artworkTask.TrySetResult(true);
                        }
                    }
                    else
                    {
                        if (!_metadataEmpty)
                        {
                            updater.Type = MediaPlaybackType.Music;
                            updater.MusicProperties.Artist = "Media Controller";

                            // Remove artwork
                            ResetArtworkToken();
                            var token = artworkCts.Token;

                            var artworkTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _currentArtworkSaveOperation = artworkTask.Task;

                            var enqueued = ArtworkDispatcher.TryEnqueue(async () =>
                            {
                                try
                                {
                                    if (token.IsCancellationRequested) return;

                                    var bytes = await SaveArtworkBytes(null);
                                    if (token.IsCancellationRequested) return;

                                    updater.Thumbnail = await CreateThumbnailFromBytesAsync(bytes);
                                    updater.Update();
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error(TAG, ex, "Error removing artwork");
                                }
                                finally
                                {
                                    artworkTask.TrySetResult(true);
                                }
                            });

                            if (!enqueued) artworkTask.TrySetResult(true);
                        }

                        _metadataEmpty = true;
                    }

                    updater.Update();
                }

                if (info.TrackData != null)
                {
                    _systemMediaTransportControls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties()
                    {
                        StartTime = TimeSpan.Zero,
                        EndTime = TimeSpan.FromSeconds(info.TrackData.Duration),
                        Position = TimeSpan.FromSeconds(info.TrackProgress)
                    });
                }

                if ((trackChanged || _isPlaying != info.IsPlaying))
                {
                    if (Settings.ShowTrackToast)
                    {
                        _ = ShowToastNotification(info.TrackData);
                    }

                    if (trackChanged && (prevTrack != null || _currentTrack != null))
                    {
                        if (TrackChanged?.HasListeners() == true)
                        {
                            TrackChanged?.Invoke(this, info.ToPlayerStateModel(true));
                        }
                    }
                    else if (_isPlaying != info.IsPlaying)
                    {
                        if (PlayerStateChanged?.HasListeners() == true)
                        {
                            PlayerStateChanged?.Invoke(this, info.ToPlayerStateModel(false));
                        }
                    }
                }
                else if (playerStateChanged)
                {
                    if (PlayerStateChanged?.HasListeners() == true)
                    {
                        PlayerStateChanged?.Invoke(this, info.ToPlayerStateModel(false));
                    }
                }
                else if (volumeChanged)
                {
                    if (VolumeStateChanged?.HasListeners() == true)
                    {
                        VolumeStateChanged?.Invoke(this, info.VolumeState);
                    }
                }

                _isPlaying = info.IsPlaying;
            }
            else
            {
                _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Closed;
                _systemMediaTransportControls.IsEnabled = false;
                _systemMediaTransportControls.ShuffleEnabled = false;
                _systemMediaTransportControls.AutoRepeatMode = MediaPlaybackAutoRepeatMode.None;

                _systemMediaTransportControls.IsPauseEnabled = true;
                _systemMediaTransportControls.IsPlayEnabled = true;
                _systemMediaTransportControls.IsStopEnabled = false;

                SystemMediaTransportControlsDisplayUpdater updater = _systemMediaTransportControls.DisplayUpdater;
                updater.ClearAll();

                _systemMediaTransportControls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties());

                if (_isPlaying || !_metadataEmpty)
                {
                    if (TrackChanged?.HasListeners() == true)
                    {
                        TrackChanged?.Invoke(this, new PlayerStateModel());
                    }
                }

                _isPlaying = false;
                _metadataEmpty = true;
            }
        }

        private void UpdateSMTCExtras(AMPlayerInfo info)
        {
            if (info != null)
            {
                var extrasChanged = (_systemMediaTransportControls.ShuffleEnabled != info.ShuffleEnabled) || (_systemMediaTransportControls.AutoRepeatMode != info.RepeatMode);
                var volumeChanged = !Equals(info.VolumeState, _currentVolume);

                _systemMediaTransportControls.ShuffleEnabled = info.ShuffleEnabled;
                _systemMediaTransportControls.AutoRepeatMode = info.RepeatMode;

                if (_npsmInfo != null)
                {
                    extrasChanged = extrasChanged || (_npsmInfo.IsRadio != info.IsRadio);

                    _npsmInfo.ShuffleEnabled = info.ShuffleEnabled;
                    _npsmInfo.RepeatMode = info.RepeatMode;
                    _npsmInfo.IsRadio = info.IsRadio;
                    _npsmInfo.SeekEnabled = info.SeekEnabled;
                }

                if (extrasChanged)
                {
                    if (PlayerStateChanged?.HasListeners() == true)
                    {
                        PlayerStateChanged?.Invoke(this, info.ToPlayerStateModel(false));
                    }
                }

                if (volumeChanged)
                {
                    if (VolumeStateChanged?.HasListeners() == true)
                    {
                        VolumeStateChanged?.Invoke(this, info.VolumeState);
                    }
                }
            }
            else
            {
                _systemMediaTransportControls.ShuffleEnabled = false;
                _systemMediaTransportControls.AutoRepeatMode = MediaPlaybackAutoRepeatMode.None;

                if (_npsmInfo != null)
                {
                    _npsmInfo.ShuffleEnabled = false;
                    _npsmInfo.RepeatMode = MediaPlaybackAutoRepeatMode.None;
                    _npsmInfo.IsRadio = false;
                    _npsmInfo.SeekEnabled = false;
                }
            }
        }

        private void SendAMPlayerCommand(AppleMusicControlButtons button)
        {
            if (!Monitor.TryEnter(_flaUiLock, 1500))
            {
                return;
            }

            try
            {
                var automation = GetOrCreateAutomation();

                // Poll for Apple Music window
                var app = AMWindow.GetWindow(automation);
                var window = app.Window;

                if (window != null)
                {
                    var windowName = window.Properties.Name.ValueOrDefault;
                    var isMiniPlayer = IsMiniPlayer(windowName);
                    var searchRoot = GetCachedOrDiscoverTransportBar(
                        automation,
                        app.WindowHandle,
                        window,
                        windowName,
                        isMiniPlayer,
                        out _) ?? window.FindFirstChild(cf => cf.ByClassName("Microsoft.UI.Content.DesktopChildSiteBridge"));

                    if (searchRoot == null)
                    {
                        return;
                    }

                    switch (button)
                    {
                        case AppleMusicControlButtons.Shuffle:
                            var shuffleBtn = searchRoot
                                .FindFirstDescendant(cf => cf.ByAutomationId("ShuffleButton"))
                                ?.AsToggleButton();
                            shuffleBtn?.Toggle();

                            // Update button state
                            _systemMediaTransportControls.ShuffleEnabled = shuffleBtn != null && shuffleBtn.IsAvailable && shuffleBtn.IsEnabled && shuffleBtn.ToggleState == FlaUI.Core.Definitions.ToggleState.On;
                            break;
                        case AppleMusicControlButtons.SkipBack:
                            searchRoot
                                .FindFirstDescendant(cf => cf.ByAutomationId("TransportControl_SkipBack"))
                                ?.AsButton()
                                ?.Click();
                            break;
                        case AppleMusicControlButtons.PlayPauseStop:
                            searchRoot
                                .FindFirstDescendant(cf => cf.ByAutomationId("TransportControl_PlayPauseStop"))
                                ?.AsButton()
                                ?.Click();
                            break;
                        case AppleMusicControlButtons.SkipForward:
                            searchRoot
                                .FindFirstDescendant(cf => cf.ByAutomationId("TransportControl_SkipForward"))
                                ?.AsButton()
                                ?.Click();
                            break;
                        case AppleMusicControlButtons.Repeat:
                            var repeatBtn = searchRoot
                                .FindFirstDescendant(cf => cf.ByAutomationId("RepeatButton"))
                                ?.AsButton();
                            ToggleRepeatButton(repeatBtn);

                            // Update button state
                            _systemMediaTransportControls.AutoRepeatMode = GetRepeatButtonState(repeatBtn);
                            break;
                    }
                }
            }
            catch (InvalidComObjectException)
            {
                ResetAutomation();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error sending Apple Music player command");
            }
            finally
            {
                Monitor.Exit(_flaUiLock);
            }
        }

        private void UpdateAMPlayerPlaybackPosition(TimeSpan requestedPlaybackPosition)
        {
            UpdateAMPlayerPlaybackPosition(requestedPlaybackPosition.TotalSeconds);
        }

        internal void UpdateAMPlayerPlaybackPosition(double timeInSeconds)
        {
            if (!Monitor.TryEnter(_flaUiLock, 1500))
            {
                return;
            }

            try
            {
                var automation = GetOrCreateAutomation();

                // Poll for Apple Music window
                var app = AMWindow.GetWindow(automation);
                var window = app.Window;

                if (window != null)
                {
                    var windowName = window.Properties.Name.ValueOrDefault;
                    var isMiniPlayer = IsMiniPlayer(windowName);
                    var searchRoot = GetCachedOrDiscoverTransportBar(
                        automation,
                        app.WindowHandle,
                        window,
                        windowName,
                        isMiniPlayer,
                        out _) ?? window.FindFirstChild(cf => cf.ByClassName("Microsoft.UI.Content.DesktopChildSiteBridge"));

                    // Progress slider
                    var progressSlider = searchRoot?.FindFirstDescendant(cf => cf.ByAutomationId("LCDScrubber").Or(new BoolCondition(isMiniPlayer).And(cf.ByAutomationId("Scrubber"))))?.AsSlider();

                    if (progressSlider != null)
                    {
                        // Set slider value (time in seconds)
                        progressSlider.Value = timeInSeconds;

                        if (PlaybackPositionChanged?.HasListeners() == true)
                        {
                            PlaybackPositionChanged?.Invoke(this, new TrackModel() { Progress = (int)timeInSeconds });
                        }
                    }
                }
            }
            catch (InvalidComObjectException)
            {
                ResetAutomation();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error updating Apple Music playback position");
            }
            finally
            {
                Monitor.Exit(_flaUiLock);
            }
        }

        private static void ToggleRepeatButton(Button repeatBtn)
        {
            if (repeatBtn != null && repeatBtn.IsAvailable && repeatBtn.IsEnabled)
            {
                if (repeatBtn.IsPatternSupported(repeatBtn.Automation.PatternLibrary.TogglePattern) && repeatBtn.AsToggleButton() is ToggleButton toggleBtn)
                {
                    toggleBtn.Toggle();
                }
                else
                {
                    // If TogglePattern is not supported, attempt to click the button to change its state
                    repeatBtn.Invoke();
                }
            }
        }

        private static MediaPlaybackAutoRepeatMode GetRepeatButtonState(Button repeatBtn)
        {
            if (repeatBtn != null && repeatBtn.IsAvailable && repeatBtn.IsEnabled)
            {
                if (repeatBtn.IsPatternSupported(repeatBtn.Automation.PatternLibrary.TogglePattern) && repeatBtn.AsToggleButton() is ToggleButton toggleBtn)
                {
                    return toggleBtn.ToggleState switch
                    {
                        FlaUI.Core.Definitions.ToggleState.Off => MediaPlaybackAutoRepeatMode.None,
                        FlaUI.Core.Definitions.ToggleState.Indeterminate => MediaPlaybackAutoRepeatMode.Track,
                        FlaUI.Core.Definitions.ToggleState.On => MediaPlaybackAutoRepeatMode.List,
                        _ => MediaPlaybackAutoRepeatMode.None,
                    };
                }
                else
                {
                    return repeatBtn.Properties.Name.ValueOrDefault switch
                    {
                        "Do Not Repeat" => MediaPlaybackAutoRepeatMode.None,
                        "Repeat One" => MediaPlaybackAutoRepeatMode.Track,
                        "Repeat All" => MediaPlaybackAutoRepeatMode.List,
                        _ => MediaPlaybackAutoRepeatMode.None,
                    };
                }
            }

            return MediaPlaybackAutoRepeatMode.None;
        }

        private static bool IsMiniPlayer(Window window)
        {
            return IsMiniPlayer(window?.Properties.Name.ValueOrDefault);
        }

        private static bool IsMiniPlayer(string windowName)
        {
            return windowName == "MiniPlayer" || windowName == "Mini Player";
        }

#if DEBUG || UNPACKAGEDDEBUG
        private void LookForChildrenAndDescendants(AutomationElement content)
        {
            if (content != null)
            {
                var descs = content.FindAllDescendants();
                var childes = content.FindAllChildren();

                void PrintItemInfo(AutomationElement item)
                {
                    var sb = new StringBuilder();

                    try
                    {
                        sb.Append($"| Name: {item.Name} | ");
                    }
                    catch { }
                    try
                    {
                        sb.Append($"| ID: {item.AutomationId} | ");
                    }
                    catch { }
                    try
                    {
                        sb.Append($"Class: {item.ClassName} | ");
                    }
                    catch { }
                    try
                    {
                        sb.Append($"Parent: {item.Parent?.Name} | ");
                    }
                    catch { }
                    try
                    {
                        sb.Append($"ParentClass: {item.Parent?.ClassName} | ");
                    }
                    catch { }

                    Trace.WriteLine(sb.ToString());
                }

                Trace.WriteLine("===================Descendants===================");
                foreach (var item in descs)
                {
                    PrintItemInfo(item);
                }

                Trace.WriteLine("===================Children===================");
                foreach (var item in childes)
                {
                    PrintItemInfo(item);
                }
            }
        }
#endif
    }
}
