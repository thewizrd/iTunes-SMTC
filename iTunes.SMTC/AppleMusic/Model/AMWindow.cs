using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using System.Diagnostics;
using Application = FlaUI.Core.Application;

namespace iTunes.SMTC.AppleMusic.Model
{
#nullable enable
    public sealed class AMWindow
    {
        private Window? window;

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

        public static AMWindow GetWindow()
        {
            return new AMWindow();
        }

        private AMWindow()
        {
            FindAppleMusicWindow();
        }

        private void FindAppleMusicWindow()
        {
            if (window == null)
            {
                try
                {
                    var processes = Process.GetProcessesByName("AppleMusic");

                    // Check if app window is available and responding
                    var process = processes.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero && p.Responding);

                    if (process != null)
                    {
                        var application = Application.Attach(process);

                        if (Wait.UntilResponsive(application.MainWindowHandle, TimeSpan.FromSeconds(5)))
                        {
                            using var automation = new UIA3Automation();
                            var window = application.GetMainWindow(automation, waitTimeout: TimeSpan.FromSeconds(5));

                            if ((window?.Name == "Apple Music" && window.ClassName == "WinUIDesktopWin32WindowClass") ||
                                window?.Name == "MiniPlayer" || window?.Name == "Mini Player")
                            {
                                this.window = window;
                            }
                        }
                    }
                }
                catch (TimeoutException) { }
            }
        }
    }
#nullable restore
}
