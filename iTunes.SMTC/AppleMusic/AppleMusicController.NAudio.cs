using iTunes.SMTC.AppleMusic.Model;
using iTunes.SMTC.Logging;
using iTunes.SMTC.Utils;
using NAudio.CoreAudioApi;

namespace iTunes.SMTC.AppleMusic
{
    public partial class AppleMusicController
    {
        private MMDeviceEnumerator MMDeviceEnumerator;
        private MMDeviceNotificationClient MMDeviceNotificationClient;
        private MMDevice MMDevice;
        private AudioEndpointVolume MMAudioEndpointVolume;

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
                    MMDeviceNotificationClient = MMDeviceEnumerator.CreateNotificationClient();
                    // Register notifications
                    MMDeviceNotificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;

                    ReloadAudioEndpoint(MMDeviceEnumerator);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error starting NAudio service");
                }
            }
        }

        private void ReloadAudioEndpoint(MMDeviceEnumerator deviceEnumerator)
        {
            UnloadAudioEndpoint();

            if (deviceEnumerator != null)
            {
                try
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
                        MMAudioEndpointVolume = MMDevice.AudioEndpointVolume;
                        LoadAudioEndpoint();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error reloading NAudio endpoint");
                    UnloadAudioEndpoint();
                }
            }
        }

        private void LoadAudioEndpoint()
        {
            if (MMAudioEndpointVolume != null)
            {
                MMAudioEndpointVolume.OnVolumeNotification += MMAudioEndpointVolume_OnVolumeNotification;

                UpdateVolumeState(MMAudioEndpointVolume);

                if (VolumeStateChanged?.HasListeners() == true)
                {
                    VolumeStateChanged?.Invoke(this, _currentVolume);
                }
            }
        }

        private void StopNAudioService()
        {
            UnloadAudioEndpoint();

            if (MMDeviceNotificationClient != null)
            {
                try
                {
                    MMDeviceNotificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged;
                    MMDeviceNotificationClient?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error stopping NAudio notification client");
                }
            }

            if (MMDeviceEnumerator != null)
            {
                try
                {
                    MMDeviceEnumerator?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error stopping NAudio service");
                }
            }

            MMDeviceEnumerator = null;
            MMDeviceNotificationClient = null;
        }

        private void UnloadAudioEndpoint()
        {
            try
            {
                if (MMAudioEndpointVolume != null)
                {
                    MMAudioEndpointVolume.OnVolumeNotification -= MMAudioEndpointVolume_OnVolumeNotification;
                    MMAudioEndpointVolume?.Dispose();
                }

                MMDevice?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error unloading NAudio endpoint");
            }

            MMDevice = null;
            MMAudioEndpointVolume = null;
            _currentVolume = null;
        }

        private void UpdateVolumeState(AudioEndpointVolume audioVolume)
        {
            _currentVolume ??= new VolumeState();
            _currentVolume.Volume = audioVolume.MasterVolumeLevelScalar;
            _currentVolume.IsMuted = audioVolume.Mute;
        }

        public void UpdateVolume(float volume)
        {
            if (MMAudioEndpointVolume != null)
            {
                try
                {
                    MMAudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(volume, 0f, 1f);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error updating system volume");
                }
            }
        }

        public void Mute(bool isMuted = true)
        {
            if (MMAudioEndpointVolume != null)
            {
                try
                {
                    MMAudioEndpointVolume.Mute = isMuted;
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error updating system mute state");
                }
            }
        }

        private void OnDefaultDeviceChanged(object sender, DefaultDeviceChangedEventArgs args)
        {
            if (args.Flow == DataFlow.Render && args.Role == Role.Multimedia)
            {
                ReloadAudioEndpoint(MMDeviceEnumerator);
            }
        }

        private void MMAudioEndpointVolume_OnVolumeNotification(AudioVolumeNotificationData data)
        {
            _currentVolume ??= new VolumeState();
            _currentVolume.Volume = data.MasterVolume;
            _currentVolume.IsMuted = data.Muted;

            if (VolumeStateChanged?.HasListeners() == true)
            {
                VolumeStateChanged?.Invoke(this, _currentVolume);
            }
        }
    }
}
