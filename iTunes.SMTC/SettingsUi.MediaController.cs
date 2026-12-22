using iTunes.SMTC.AppleMusic;
using iTunes.SMTC.iTunes;
using iTunes.SMTC.Remote;

namespace iTunes.SMTC
{
    public partial class SettingsUi
    {
        private readonly Dictionary<string, BaseController> ControllerRegistry = [];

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
        }

        private void Controller_OnControllerInitialized(object sender, ControllerInitializedEventArgs e)
        {
            if (sender is IRemoteMediaSession remoteSession)
            {
                RemoteMediaServer.Instance.SessionManager.RegisterSession(remoteSession);

                if (!RemoteMediaServer.Instance.IsRunning)
                {
                    RemoteMediaServer.Instance.Start();
                }

                UpdateRemoteMenuItem();
            }
        }

        private void Controller_OnControllerDestroyed(object sender, ControllerDestroyedEventArgs e)
        {
            if (sender is IRemoteMediaSession remoteSession)
            {
                RemoteMediaServer.Instance.SessionManager.UnregisterSession(remoteSession.Key);

                if (!RemoteMediaServer.Instance.SessionManager.HasRegisteredSessions)
                {
                    RemoteMediaServer.Instance.Stop();
                }

                UpdateRemoteMenuItem();
            }
        }

        private void UpdateRemoteMenuItem()
        {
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
    }
}
