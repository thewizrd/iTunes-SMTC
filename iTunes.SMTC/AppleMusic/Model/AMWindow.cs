using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace iTunes.SMTC.AppleMusic.Model
{
#nullable enable
    public sealed class AMWindow
    {
        private const uint WM_NULL = 0x0000;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint RESPONSIVENESS_TIMEOUT_MS = 500;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint msg,
            UIntPtr wParam,
            IntPtr lParam,
            uint flags,
            uint timeout,
            out UIntPtr lpdwResult);

        private readonly UIA3Automation _automation;
        private Window? window;

        public IntPtr WindowHandle { get; private set; }

        public Window? Window
        {
            get
            {
                if (window == null)
                {
                    FindAppleMusicWindow();
                }

                return window;
            }
        }

        public static UIA3Automation CreateAutomation()
        {
            return new UIA3Automation()
            {
                ConnectionTimeout = TimeSpan.FromMilliseconds(1000),
                TransactionTimeout = TimeSpan.FromMilliseconds(2500),
                ConnectionRecoveryBehavior = ConnectionRecoveryBehaviorOptions.Enabled
            };
        }

        public static AMWindow GetWindow(UIA3Automation automation)
        {
            return new AMWindow(automation);
        }

        private AMWindow(UIA3Automation automation)
        {
            _automation = automation;
            FindAppleMusicWindow();
        }

        private void FindAppleMusicWindow()
        {
            if (window != null)
            {
                return;
            }

            Process[]? processes = null;
            try
            {
                processes = Process.GetProcessesByName("AppleMusic");

                IntPtr targetHwnd = IntPtr.Zero;
                foreach (var p in processes)
                {
                    try
                    {
                        var hwnd = p.MainWindowHandle;
                        if (hwnd != IntPtr.Zero && IsWindowResponsive(hwnd))
                        {
                            targetHwnd = hwnd;
                            break;
                        }
                    }
                    catch
                    {
                        // Process may have exited or be inaccessible
                    }
                }

                if (targetHwnd != IntPtr.Zero)
                {
                    var element = _automation.FromHandle(targetHwnd);
                    var candidate = element?.AsWindow();

                    if (candidate != null)
                    {
                        var name = candidate.Name;
                        if ((name == "Apple Music" && candidate.ClassName == "WinUIDesktopWin32WindowClass") ||
                            name == "MiniPlayer" || name == "Mini Player")
                        {
                            this.window = candidate;
                            this.WindowHandle = targetHwnd;
                        }
                    }
                }
            }
            catch
            {
                // Window may be unavailable, closed, or unresponsive
                this.window = null;
            }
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
        }

        internal static bool IsWindowResponsive(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            return SendMessageTimeout(
                hwnd,
                WM_NULL,
                UIntPtr.Zero,
                IntPtr.Zero,
                SMTO_ABORTIFHUNG,
                RESPONSIVENESS_TIMEOUT_MS,
                out _) != IntPtr.Zero;
        }
    }
#nullable restore
}
