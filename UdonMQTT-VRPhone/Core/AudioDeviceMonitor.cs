using NAudio.CoreAudioApi;

namespace VRPhoneController
{
    /// <summary>
    /// Monitors system audio device topology changes via the Core Audio device notifications.
    /// Debounces rapid changes (USB flicker, driver restart) into a single callback.
    /// </summary>
    internal sealed class AudioDeviceMonitor : IDisposable
    {
        private readonly MMDeviceEnumerator _enumerator;
        private readonly MMDeviceNotificationClient _client;
        private readonly System.Threading.Timer _debounceTimer;
        private readonly int _debounceMs;
        private readonly object _lock = new();
        private bool _disposed;

        /// <summary>
        /// Fired on a ThreadPool thread after any audio device add/remove/state change.
        /// Consumers should re-check whether their configured device index is still valid.
        /// </summary>
        public event Action? DeviceTopologyChanged;

        public AudioDeviceMonitor(int debounceMs = 600)
        {
            _debounceMs = debounceMs;
            _enumerator = new MMDeviceEnumerator();
            _debounceTimer = new System.Threading.Timer(_ => FireDebounced(), null, Timeout.Infinite, Timeout.Infinite);

            // Property changes are left out: they say nothing about which devices exist.
            _client = _enumerator.CreateNotificationClient(false);
            _client.DeviceStateChanged += (_, _) => ScheduleCheck();
            _client.DeviceAdded += (_, _) => ScheduleCheck();
            _client.DeviceRemoved += (_, _) => ScheduleCheck();
            _client.DefaultDeviceChanged += (_, _) => ScheduleCheck();
        }

        /// <summary>
        /// Returns true if the given WaveOut device index is currently usable.
        /// Index -1 (Windows default) returns true if any render device exists.
        /// </summary>
        public static bool IsPlaybackDeviceAvailable(int waveOutIndex)
        {
            try
            {
                int count = NAudio.Wave.WaveOut.DeviceCount;
                return waveOutIndex == -1 ? count > 0 : (waveOutIndex >= 0 && waveOutIndex < count);
            }
            catch { return false; }
        }

        /// <summary>
        /// Returns true if the given WaveIn device index is currently usable.
        /// Index -1 (Windows default) returns true if any capture device exists.
        /// </summary>
        public static bool IsRecordingDeviceAvailable(int waveInIndex)
        {
            try
            {
                int count = NAudio.Wave.WaveIn.DeviceCount;
                return waveInIndex == -1 ? count > 0 : (waveInIndex >= 0 && waveInIndex < count);
            }
            catch { return false; }
        }

        private void ScheduleCheck()
        {
            lock (_lock)
            {
                if (!_disposed)
                    _debounceTimer.Change(_debounceMs, Timeout.Infinite);
            }
        }

        private void FireDebounced()
        {
            try { DeviceTopologyChanged?.Invoke(); }
            catch { /* subscriber error */ }
        }

        public void Dispose()
        {
            lock (_lock) { _disposed = true; }
            try { _client.Dispose(); } catch { }
            _debounceTimer.Dispose();
            _enumerator.Dispose();
        }
    }
}