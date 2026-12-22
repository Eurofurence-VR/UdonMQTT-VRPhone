using NAudio.CoreAudioApi;
using VRPhoneController;

namespace VRPhoneGUI.Services
{
    /// <summary>
    /// Peak levels of the two audio devices of the phone, as Windows measures them. The recording
    /// device has a level only while something records from it, which the phone does during a call.
    /// </summary>
    public sealed class AudioMeters : IDisposable
    {
        private readonly Meter _playback = new(DataFlow.Render);
        private readonly Meter _recording = new(DataFlow.Capture);

        /// <summary>Peaks since the last call, 0 to 1.</summary>
        public (double Playback, double Recording) Read()
            => (_playback.Read(PhoneStatus.Playback), _recording.Read(PhoneStatus.Recording));

        public void Dispose()
        {
            _playback.Dispose();
            _recording.Dispose();
        }

        private sealed class Meter : IDisposable
        {
            private const int RetryMs = 5000;

            private readonly DataFlow _flow;
            private MMDevice? _device;
            private string _name = "";
            private long _openedMs = -RetryMs;

            public Meter(DataFlow flow) => _flow = flow;

            public double Read(PhoneStatus.AudioDevice wanted)
            {
                // looks the device up again now and then: the default device can change
                long now = Environment.TickCount64;
                if (wanted.Name != _name || now - _openedMs >= RetryMs)
                {
                    Dispose();
                    _name = wanted.Name;
                    _openedMs = now;
                    if (_name.Length > 0) _device = Open(wanted);
                }
                try { return _device?.AudioMeterInformation.MasterPeakValue ?? 0; }
                catch { Dispose(); return 0; }
            }

            private MMDevice? Open(PhoneStatus.AudioDevice wanted)
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    if (wanted.Configured.Length == 0 || !wanted.Found)
                        return enumerator.GetDefaultAudioEndpoint(_flow, Role.Console);

                    // the phone knows its devices by their WaveOut name, which Windows cuts after 31 characters
                    MMDevice? match = null;
                    foreach (var device in enumerator.EnumerateAudioEndPoints(_flow, DeviceState.Active))
                    {
                        if (match == null && device.FriendlyName.StartsWith(wanted.Name, StringComparison.OrdinalIgnoreCase)) match = device;
                        else device.Dispose();
                    }
                    return match;
                }
                catch { return null; }
            }

            public void Dispose()
            {
                _device?.Dispose();
                _device = null;
            }
        }
    }
}
