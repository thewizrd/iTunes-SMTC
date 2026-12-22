using iTunes.SMTC.Logging;
using iTunes.SMTC.Remote.Model;
using iTunes.SMTC.Utils;
using NAudio.CoreAudioApi;

namespace iTunes.SMTC.Remote
{
    public sealed class SystemVolumeService : IDisposable
    {
        private const string TAG = nameof(SystemVolumeService);

        private MMDeviceEnumerator _deviceEnumerator;
        private MMDeviceNotificationClient _notificationClient;
        private MMDevice _device;
        private AudioEndpointVolume _endpointVolume;
        private VolumeState _currentVolume;

        public event EventHandler<VolumeState> VolumeStateChanged;

        public VolumeState CurrentVolume => _currentVolume?.Clone();

        public void Start()
        {
            if (_deviceEnumerator != null)
            {
                Stop();
            }

            if (Environment.OSVersion.Version.Major >= 6)
            {
                try
                {
                    // This functionality is only supported on Windows Vista or newer.
                    _deviceEnumerator ??= new MMDeviceEnumerator();
                    _notificationClient = _deviceEnumerator.CreateNotificationClient();
                    _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;

                    ReloadAudioEndpoint(_deviceEnumerator);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error starting NAudio system volume service");
                }
            }
        }

        public void Stop()
        {
            UnloadAudioEndpoint();

            if (_notificationClient != null)
            {
                try
                {
                    _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged;
                    _notificationClient.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error stopping NAudio notification client");
                }
            }

            if (_deviceEnumerator != null)
            {
                try
                {
                    _deviceEnumerator.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error stopping NAudio system volume service");
                }
            }

            _deviceEnumerator = null;
            _notificationClient = null;
        }

        public void UpdateVolume(float volume)
        {
            var endpoint = _endpointVolume;
            if (endpoint != null)
            {
                try
                {
                    endpoint.MasterVolumeLevelScalar = Math.Clamp(volume, 0f, 1f);
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error updating system volume");
                }
            }
        }

        public void Mute(bool isMuted = true)
        {
            var endpoint = _endpointVolume;
            if (endpoint != null)
            {
                try
                {
                    endpoint.Mute = isMuted;
                }
                catch (Exception ex)
                {
                    Logger.Error(TAG, ex, "Error updating system mute state");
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
                        _device = deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    }
                    else
                    {
                        _device = null;
                    }

                    if (_device != null)
                    {
                        _endpointVolume = _device.AudioEndpointVolume;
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
            if (_endpointVolume != null)
            {
                _endpointVolume.OnVolumeNotification += OnVolumeNotification;

                _currentVolume = new VolumeState
                {
                    Volume = _endpointVolume.MasterVolumeLevelScalar,
                    IsMuted = _endpointVolume.Mute
                };

                if (VolumeStateChanged?.HasListeners() == true)
                {
                    VolumeStateChanged?.Invoke(this, _currentVolume.Clone());
                }
            }
        }

        private void UnloadAudioEndpoint()
        {
            try
            {
                if (_endpointVolume != null)
                {
                    _endpointVolume.OnVolumeNotification -= OnVolumeNotification;
                    _endpointVolume.Dispose();
                }

                _device?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Error(TAG, ex, "Error unloading NAudio endpoint");
            }

            _device = null;
            _endpointVolume = null;
            _currentVolume = null;
        }

        private void OnDefaultDeviceChanged(object sender, DefaultDeviceChangedEventArgs args)
        {
            if (args.Flow == DataFlow.Render && args.Role == Role.Multimedia)
            {
                ReloadAudioEndpoint(_deviceEnumerator);
            }
        }

        private void OnVolumeNotification(AudioVolumeNotificationData data)
        {
            _currentVolume = new VolumeState
            {
                Volume = data.MasterVolume,
                IsMuted = data.Muted
            };

            if (VolumeStateChanged?.HasListeners() == true)
            {
                VolumeStateChanged?.Invoke(this, _currentVolume.Clone());
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
