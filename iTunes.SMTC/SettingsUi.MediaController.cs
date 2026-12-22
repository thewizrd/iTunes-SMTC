using iTunes.SMTC.AppleMusic;
using iTunes.SMTC.iTunes;
using iTunes.SMTC.Remote;

namespace iTunes.SMTC
{
    public partial class SettingsUi
    {
        private readonly Dictionary<string, BaseController> ControllerRegistry = [];
        private readonly object _remoteServerSyncLock = new();
        private ExternalSmtcSessionWatcher _externalSmtcWatcher;

        private void InitializeControllers()
        {
            ControllerRegistry.Add("iTunes", new iTunesController());
            ControllerRegistry.Add("AMPreview", new AppleMusicController());

            foreach (var entry in ControllerRegistry)
            {
                var controller = entry.Value;

                controller.ControllerInitialized += Controller_OnControllerInitialized;
                controller.ControllerDestroyed += Controller_OnControllerDestroyed;

                controller.EnableControllerIfAllowed();
            }

            _externalSmtcWatcher = new ExternalSmtcSessionWatcher(RemoteMediaServer.Instance.SessionManager);
            _externalSmtcWatcher.SessionsChanged += ExternalSmtcWatcher_SessionsChanged;
            EnableExternalSmtcSessions(Settings.EnableExternalSmtcSessions);
        }

        private void ExternalSmtcWatcher_SessionsChanged(object sender, EventArgs e)
        {
            SyncRemoteServerState();
        }

        private void Controller_OnControllerInitialized(object sender, ControllerInitializedEventArgs e)
        {
            if (sender is IRemoteMediaSession remoteSession)
            {
                RemoteMediaServer.Instance.SessionManager.RegisterSession(remoteSession);
                SyncRemoteServerState();
            }
        }

        private void Controller_OnControllerDestroyed(object sender, ControllerDestroyedEventArgs e)
        {
            if (sender is IRemoteMediaSession remoteSession)
            {
                RemoteMediaServer.Instance.SessionManager.UnregisterSession(remoteSession.Key);
                SyncRemoteServerState();
            }
        }

        private void SyncRemoteServerState()
        {
            lock (_remoteServerSyncLock)
            {
                if (RemoteMediaServer.Instance.SessionManager.HasRegisteredSessions)
                {
                    if (!RemoteMediaServer.Instance.IsRunning)
                    {
                        RemoteMediaServer.Instance.Start();
                    }
                }
                else if (RemoteMediaServer.Instance.IsRunning)
                {
                    RemoteMediaServer.Instance.Stop();
                }
            }

            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke((Action)UpdateRemoteMenuItem);
                }
                catch { }
            }
            else
            {
                UpdateRemoteMenuItem();
            }
        }

        private void UpdateRemoteMenuItem()
        {
            if (IsDisposed)
            {
                return;
            }

            var isRunning = RemoteMediaServer.Instance.IsRunning;
            var serviceUri = RemoteMediaServer.Instance.ServiceUri;

            AMRemoteMenuItem.Visible = isRunning;
            AMRemoteSeparator.Visible = isRunning;

            if (isRunning && serviceUri != null)
            {
                AMRemoteMenuItem.Text = $"Remote – {serviceUri.Host}:{serviceUri.Port:0000}";
            }
            else
            {
                AMRemoteMenuItem.Text = null;
            }
        }

        private void EnableController(string controllerName, bool enable)
        {
            var controller = ControllerRegistry.GetValueOrDefault(controllerName);
            controller?.EnableController(enable);
        }

        private void EnableExternalSmtcSessions(bool enable)
        {
            if (_externalSmtcWatcher == null)
            {
                return;
            }

            if (enable)
            {
                _externalSmtcWatcher.Start();
            }
            else
            {
                _externalSmtcWatcher.Stop();
            }

            SyncRemoteServerState();
        }
    }
}
