using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace iTunes.SMTC.iTunes
{
    internal sealed class iTunesFlaUIArtwork : IDisposable
    {
        private const string TAG = nameof(iTunesFlaUIArtwork);
        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        private readonly object _lock = new();
        private UIA3Automation _automation;
        private bool _disposed;

        private UIA3Automation GetOrCreateAutomation()
        {
            return _automation ??= new UIA3Automation()
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(500),
                TransactionTimeout = TimeSpan.FromMilliseconds(1500),
                ConnectionRecoveryBehavior = ConnectionRecoveryBehaviorOptions.Enabled
            };
        }

        private void ResetAutomation()
        {
            try
            {
                _automation?.Dispose();
            }
            catch { }
            _automation = null;
        }

        /// <summary>
        /// Locates the iTunes LCD artwork element via FlaUI and captures its pixels from iTunes'
        /// window buffer via PrintWindow (works even when another window covers iTunes; returns null if minimized).
        /// </summary>
        public byte[] CaptureArtwork()
        {
            if (_disposed || !Monitor.TryEnter(_lock, 1000))
            {
                return null;
            }

            try
            {
                if (_disposed)
                {
                    return null;
                }

                var hwnd = FindResponsiveiTunesWindowHandle();
                if (hwnd == IntPtr.Zero || IsIconic(hwnd))
                {
                    return null;
                }

                if (!GetWindowRect(hwnd, out var winRect) || winRect.Width <= 0 || winRect.Height <= 0)
                {
                    return null;
                }

                var automation = GetOrCreateAutomation();
                var window = automation.FromHandle(hwnd)?.AsWindow();
                if (window == null)
                {
                    return null;
                }

                var uiaWinRect = window.BoundingRectangle;
                if (uiaWinRect.IsEmpty || uiaWinRect.Width <= 0 || uiaWinRect.Height <= 0)
                {
                    return null;
                }

                var artworkEl = FindArtworkElement(window);
                if (artworkEl == null)
                {
                    return null;
                }

                var elRect = artworkEl.BoundingRectangle;
                if (elRect.IsEmpty || elRect.Width <= 0 || elRect.Height <= 0)
                {
                    return null;
                }

                // Map UIA coordinates into GetWindowRect pixel coordinates (handles DPI scaling)
                double scaleX = (double)winRect.Width / uiaWinRect.Width;
                double scaleY = (double)winRect.Height / uiaWinRect.Height;

                int cropX = (int)Math.Round((elRect.Left - uiaWinRect.Left) * scaleX);
                int cropY = (int)Math.Round((elRect.Top - uiaWinRect.Top) * scaleY);
                int cropW = (int)Math.Round(elRect.Width * scaleX);
                int cropH = (int)Math.Round(elRect.Height * scaleY);

                // Clamp within window bounds
                cropX = Math.Clamp(cropX, 0, winRect.Width - 1);
                cropY = Math.Clamp(cropY, 0, winRect.Height - 1);
                cropW = Math.Clamp(cropW, 0, winRect.Width - cropX);
                cropH = Math.Clamp(cropH, 0, winRect.Height - cropY);

                if (cropW < 16 || cropH < 16)
                {
                    return null;
                }

                return CaptureWindowRegion(hwnd, winRect.Width, winRect.Height, new Rectangle(cropX, cropY, cropW, cropH));
            }
            catch (InvalidComObjectException)
            {
                ResetAutomation();
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug(TAG, ex, "Error capturing iTunes artwork via FlaUI");
                return null;
            }
            finally
            {
                Monitor.Exit(_lock);
            }
        }

        private static IntPtr FindResponsiveiTunesWindowHandle()
        {
            Process[] processes = null;
            try
            {
                processes = Process.GetProcessesByName("iTunes");
                foreach (var p in processes)
                {
                    try
                    {
                        var hwnd = p.MainWindowHandle;
                        if (hwnd != IntPtr.Zero && AMWindow.IsWindowResponsive(hwnd))
                        {
                            return hwnd;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (processes != null)
                {
                    foreach (var p in processes)
                    {
                        p.Dispose();
                    }
                }
            }

            return IntPtr.Zero;
        }

        private static AutomationElement FindArtworkElement(Window window)
        {
            // Direct child of iTunes window: [ControlType.Group] Name='LCD section' Class='Static'
            var lcdSection = window.FindFirstChild(cf => cf.ByName("LCD section"));

            // Fallback for non-English locales: find the top LCD group control
            if (lcdSection == null)
            {
                var children = window.FindAllChildren();
                foreach (var child in children)
                {
                    if (child.Properties.ControlType.ValueOrDefault == ControlType.Group &&
                        child.Properties.ClassName.ValueOrDefault == "Static")
                    {
                        var rect = child.BoundingRectangle;
                        if (!rect.IsEmpty && rect.Height >= 30 && rect.Height <= 100 && rect.Width >= 200)
                        {
                            lcdSection = child;
                            break;
                        }
                    }
                }
            }

            if (lcdSection == null)
            {
                return null;
            }

            // Direct child of LCD section: [ControlType.Pane] Name='switch to miniplayer' Class='Static' (44x44)
            var artworkEl = lcdSection.FindFirstChild(cf => cf.ByName("switch to miniplayer"));
            if (artworkEl != null)
            {
                return artworkEl;
            }

            // Fallback for non-English locales: square Static Pane inside LCD section
            var lcdChildren = lcdSection.FindAllChildren();
            foreach (var child in lcdChildren)
            {
                if (child.Properties.ControlType.ValueOrDefault == ControlType.Pane &&
                    child.Properties.ClassName.ValueOrDefault == "Static")
                {
                    var rect = child.BoundingRectangle;
                    if (!rect.IsEmpty && rect.Width >= 24 && rect.Height >= 24 && Math.Abs(rect.Width - rect.Height) <= 4)
                    {
                        return child;
                    }
                }
            }

            return null;
        }

        private static byte[] CaptureWindowRegion(IntPtr hwnd, int winWidth, int winHeight, Rectangle cropRect)
        {
            using var fullBmp = new Bitmap(winWidth, winHeight, PixelFormat.Format32bppArgb);
            bool captured = TryPrintWindow(hwnd, fullBmp, PW_RENDERFULLCONTENT);

            if (!captured)
            {
                captured = TryPrintWindow(hwnd, fullBmp, 0);
            }

            if (!captured)
            {
                return null;
            }

            using var cropped = fullBmp.Clone(cropRect, PixelFormat.Format32bppArgb);

            // If PW_RENDERFULLCONTENT produced a completely transparent region, retry with standard PrintWindow
            if (IsCompletelyTransparent(cropped))
            {
                if (!TryPrintWindow(hwnd, fullBmp, 0))
                {
                    return null;
                }

                using var fallbackCropped = fullBmp.Clone(cropRect, PixelFormat.Format32bppArgb);
                if (IsCompletelyTransparent(fallbackCropped))
                {
                    return null;
                }

                using var fallbackMs = new MemoryStream();
                fallbackCropped.Save(fallbackMs, ImageFormat.Png);
                return fallbackMs.ToArray();
            }

            using var ms = new MemoryStream();
            cropped.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        private static bool TryPrintWindow(IntPtr hwnd, Bitmap target, uint flags)
        {
            using var g = Graphics.FromImage(target);
            IntPtr hdc = g.GetHdc();
            try
            {
                return PrintWindow(hwnd, hdc, flags);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        private static bool IsCompletelyTransparent(Bitmap bmp)
        {
            int stepX = Math.Max(1, bmp.Width / 8);
            int stepY = Math.Max(1, bmp.Height / 8);

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    if (bmp.GetPixel(x, y).A != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                ResetAutomation();
            }
        }
    }
}
