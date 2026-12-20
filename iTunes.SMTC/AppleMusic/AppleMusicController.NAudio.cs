using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Utils;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Diagnostics;

namespace iTunes.SMTC.AppleMusic
{
    public partial class AppleMusicController : IMMNotificationClient, IAudioSessionEventsHandler
    {
        private MMDeviceEnumerator MMDeviceEnumerator;
        private MMDevice MMDevice;
        private AudioSessionManager MMAudioSessionManager;
        private AudioSessionControl MMAudioSession;

        private const string AUDIO_SESSION_PROCESS = "AMPLibraryAgent";

        private void StartNAudioService()
        {
            if (MMDeviceEnumerator != null)
            {
                StopNAudioService();
            }

            if (Environment.OSVersion.Version.Major >= 6)
            {
                try
                {
                    // This functionality is only supported on Windows Vista or newer.
                    MMDeviceEnumerator ??= new MMDeviceEnumerator();
                    MMDeviceEnumerator.RegisterEndpointNotificationCallback(this);
                    ReloadSession(MMDeviceEnumerator);
                    PlayerStateChanged += NAudio_PlayerStateChanged;
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error starting NAudio service");
                }
            }
        }

        private void ReloadSession(MMDeviceEnumerator deviceEnumerator)
        {
            UnloadAudioSession();
            if (deviceEnumerator != null)
            {
                if (deviceEnumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                {
                    MMDevice = deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                }
                else
                {
                    MMDevice = null;
                }

                if (MMDevice != null)
                {
                    MMAudioSessionManager = MMDevice.AudioSessionManager;
                    MMAudioSessionManager.OnSessionCreated += MMAudioSessionManager_OnSessionCreated;

                    var amplProcesses = Process.GetProcessesByName(AUDIO_SESSION_PROCESS);

                    for (int i = 0; i < amplProcesses.Length; i++)
                    {
                        var amplProcess = amplProcesses[i];
                        var sessionFound = false;

                        if (amplProcess != null)
                        {
                            var sessions = MMAudioSessionManager.Sessions;

                            for (int j = 0; j < sessions.Count; j++)
                            {
                                var session = sessions[j];

                                if (session.GetProcessID == amplProcess.Id && (session.State == AudioSessionState.AudioSessionStateActive || session.AudioMeterInformation?.PeakValues?.Count > 0))
                                {
                                    MMAudioSession = session;
                                    sessionFound = true;
                                    break;
                                }
                            }

                            if (sessionFound)
                            {
                                LoadAudioSession();
                            }
                        }
                    }
                }
            }
        }

        private void MMAudioSessionManager_OnSessionCreated(object sender, IAudioSessionControl newSession)
        {
            var amplProcesses = Process.GetProcessesByName(AUDIO_SESSION_PROCESS);

            for (int i = 0; i < amplProcesses.Length; i++)
            {
                var amplProcess = amplProcesses[i];

                if (newSession is AudioSessionControl ctrl && ctrl.GetProcessID == amplProcess.Id && (ctrl.State == AudioSessionState.AudioSessionStateActive || ctrl.AudioMeterInformation?.PeakValues?.Count > 0))
                {
                    UnloadAudioSession();

                    MMAudioSession = ctrl;

                    LoadAudioSession();
                    break;
                }
            }
        }

        private void LoadAudioSession()
        {
            if (MMAudioSession != null)
            {
                MMAudioSession.RegisterEventClient(this);

                UpdateVolumeState(MMAudioSession.SimpleAudioVolume);

                if (VolumeStateChanged?.HasListeners() == true)
                {
                    VolumeStateChanged?.Invoke(this, _currentVolume);
                }
            }
        }

        private void StopNAudioService()
        {
            PlayerStateChanged -= NAudio_PlayerStateChanged;

            if (MMDeviceEnumerator != null)
            {
                try
                {
                    MMDeviceEnumerator.UnregisterEndpointNotificationCallback(this);
                    MMDeviceEnumerator?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error stopping NAudio service");
                }
            }

            MMDeviceEnumerator = null;
            MMDevice = null;
            MMAudioSessionManager = null;
            MMAudioSession = null;
        }

        private void UnloadAudioSession()
        {
            try
            {
                MMAudioSession?.UnRegisterEventClient(this);
                MMAudioSession?.Dispose();

                if (MMAudioSessionManager != null)
                {
                    MMAudioSessionManager.OnSessionCreated -= MMAudioSessionManager_OnSessionCreated;
                    MMAudioSessionManager?.Dispose();
                }

                MMDevice?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error unloading NAudio session");
            }

            MMDevice = null;
            MMAudioSessionManager = null;
            MMAudioSession = null;
        }

        private void UpdateVolumeState(SimpleAudioVolume audioVolume)
        {
            _currentVolume ??= new Model.VolumeState();
            _currentVolume.Volume = audioVolume.Volume;
            _currentVolume.IsMuted = audioVolume.Mute;
        }

        public void UpdateVolume(float volume)
        {
            if (MMAudioSession != null)
            {
                MMAudioSession.SimpleAudioVolume.Volume = volume;
            }
        }

        public void Mute(bool isMuted = true)
        {
            if (MMAudioSession != null)
            {
                MMAudioSession.SimpleAudioVolume.Mute = isMuted;
            }
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }

        public void OnDeviceAdded(string pwstrDeviceId) { }

        public void OnDeviceRemoved(string deviceId) { }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
            {
                ReloadSession(MMDeviceEnumerator);
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void OnVolumeChanged(float volume, bool isMuted)
        {
            _currentVolume ??= new Model.VolumeState();
            _currentVolume.Volume = volume;
            _currentVolume.IsMuted = isMuted;

            if (VolumeStateChanged?.HasListeners() == true)
            {
                VolumeStateChanged?.Invoke(this, _currentVolume);
            }
        }

        public void OnDisplayNameChanged(string displayName) { }

        public void OnIconPathChanged(string iconPath) { }

        public void OnChannelVolumeChanged(uint channelCount, nint newVolumes, uint channelIndex) { }

        public void OnGroupingParamChanged(ref Guid groupingId) { }

        public void OnStateChanged(AudioSessionState state)
        {
            // Find the active session
            if (state != AudioSessionState.AudioSessionStateActive && MMDeviceEnumerator != null)
            {
                ReloadSession(MMDeviceEnumerator);
            }
        }

        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
        {
            UnloadAudioSession();
        }

        private void NAudio_PlayerStateChanged(object sender, PlayerStateModel e)
        {
            // Reload active session if current is inactive and player is playing
            if (e.IsPlaying && MMDeviceEnumerator != null &&
                MMAudioSession != null && MMAudioSession.State != AudioSessionState.AudioSessionStateActive)
            {
                ReloadSession(MMDeviceEnumerator);
            }
        }
    }
}
