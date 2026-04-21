using System;
using System.Threading;
using NAudio.Wave;

namespace VRPhoneController
{
    /// <summary>
    /// DTMF generator + player using NAudio WaveOut device indices.
    /// Opens the audio device on demand and releases it after an idle period
    /// to avoid "NoDriver" failures from long-lived WaveOut handles.
    /// </summary>
    sealed class DTMFGenerator : IDisposable
    {
        private readonly int _deviceIndex;
        private readonly int sampleRate;
        private readonly int channels;
        private readonly float amplitude;

        private readonly object _lock = new object();

        private WaveOutEvent? _output;
        private BufferedWaveProvider? _buffer;
        private System.Threading.Timer? _idleTimer;
        private bool _disposed;

        /// <summary>
        /// How long the device stays open after the last tone before being released.
        /// </summary>
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(3);

        public DTMFGenerator(int waveOutDeviceIndex, int sampleRate = 8000, int channels = 1, float amplitude = 0.18f)
        {
            _deviceIndex = waveOutDeviceIndex;
            this.sampleRate = sampleRate;
            this.channels = channels;
            this.amplitude = Math.Clamp(amplitude, 0f, 1f);
        }

        public void EnqueueDigit(char digit, int toneMs = 160, int gapMs = 40)
        {
            if (_disposed) return;
            if (!TryGetDtmfFreqs(digit, out var f1, out var f2))
                return;

            lock (_lock)
            {
                if (_disposed) return;

                OpenAudioPlaybackDevice();
                if (_buffer == null) return; // device open failed

                var tone = GenerateDtmfPcm16(f1, f2, toneMs);
                _buffer.AddSamples(tone, 0, tone.Length);

                if (gapMs > 0)
                {
                    var silence = GenerateSilencePcm16(gapMs);
                    _buffer.AddSamples(silence, 0, silence.Length);
                }

                ResetIdleTimer();
            }
        }

        public void EnqueueDigits(string digits, int toneMs = 160, int gapMs = 40)
        {
            if (string.IsNullOrWhiteSpace(digits)) return;
            foreach (var ch in digits.Trim())
                EnqueueDigit(ch, toneMs, gapMs);
        }

        /// <summary>
        /// Opens the WaveOut device if not already playing. Must be called under <see cref="_lock"/>.
        /// </summary>
        private void OpenAudioPlaybackDevice()
        {
            if (_output?.PlaybackState == PlaybackState.Playing)
                return;

            // Previous device died or was idle-closed; tear down before reopening.
            CloseDeviceCore();

            try
            {
                var fmt = new WaveFormat(sampleRate, 16, channels);

                _buffer = new BufferedWaveProvider(fmt)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromSeconds(2),
                    ReadFully = true
                };

                _output = new WaveOutEvent
                {
                    DeviceNumber = _deviceIndex,
                    DesiredLatency = 80
                };

                _output.Init(_buffer);
                _output.Play();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DTMF] Failed to open audio device: {ex.Message}");
                CloseDeviceCore();
            }
        }

        /// <summary>
        /// (Re)starts the idle timer. Must be called under <see cref="_lock"/>.
        /// </summary>
        private void ResetIdleTimer()
        {
            _idleTimer?.Dispose();
            _idleTimer = new System.Threading.Timer(OnIdleTimeout, null, IdleTimeout, Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Fires on a thread-pool thread after no tones have been enqueued for <see cref="IdleTimeout"/>.
        /// Releases the WaveOut device so it doesn't go stale.
        /// </summary>
        private void OnIdleTimeout(object? state)
        {
            lock (_lock)
            {
                if (_disposed) return;

                // If the buffer still has data being played back, check again shortly.
                if (_buffer is { BufferedBytes: > 0 })
                {
                    ResetIdleTimer();
                    return;
                }

                Console.WriteLine("[DTMF] Idle timeout reached; releasing audio device.");
                CloseDeviceCore();
            }
        }

        /// <summary>
        /// Tears down WaveOut, buffer and idle timer. Must be called under <see cref="_lock"/>.
        /// </summary>
        private void CloseDeviceCore()
        {
            try { _idleTimer?.Dispose(); } catch { }
            _idleTimer = null;

            try { _output?.Stop(); } catch { }
            try { _output?.Dispose(); } catch { }
            _output = null;
            _buffer = null;
        }

        private byte[] GenerateDtmfPcm16(double f1, double f2, int durationMs)
        {
            int samples = (int)((durationMs / 1000.0) * sampleRate);
            var bytes = new byte[samples * channels * 2]; // 16-bit

            int rampSamples = Math.Max(1, (int)(0.005 * sampleRate)); // ~5ms

            for (int n = 0; n < samples; n++)
            {
                double t = (double)n / sampleRate;

                // two sines averaged
                double s = (Math.Sin(2 * Math.PI * f1 * t) + Math.Sin(2 * Math.PI * f2 * t)) * 0.5;

                // attack/release envelope to avoid clicks
                double env = 1.0;
                if (n < rampSamples) env = (double)n / rampSamples;
                else if (n > samples - rampSamples) env = (double)(samples - n) / rampSamples;

                s *= (amplitude * env);

                short pcm = (short)Math.Clamp((int)(s * short.MaxValue), short.MinValue, short.MaxValue);

                for (int ch = 0; ch < channels; ch++)
                {
                    int offset = (n * channels + ch) * 2;
                    bytes[offset + 0] = (byte)(pcm & 0xFF);
                    bytes[offset + 1] = (byte)((pcm >> 8) & 0xFF);
                }
            }

            return bytes;
        }

        private byte[] GenerateSilencePcm16(int durationMs)
        {
            int samples = (int)((durationMs / 1000.0) * sampleRate);
            return new byte[samples * channels * 2];
        }

        private static bool TryGetDtmfFreqs(char digit, out double fLow, out double fHigh)
        {
            fLow = fHigh = 0;
            return digit switch
            {
                '1' => Set(697, 1209, out fLow, out fHigh),
                '2' => Set(697, 1336, out fLow, out fHigh),
                '3' => Set(697, 1477, out fLow, out fHigh),
                'A' or 'a' => Set(697, 1633, out fLow, out fHigh),

                '4' => Set(770, 1209, out fLow, out fHigh),
                '5' => Set(770, 1336, out fLow, out fHigh),
                '6' => Set(770, 1477, out fLow, out fHigh),
                'B' or 'b' => Set(770, 1633, out fLow, out fHigh),

                '7' => Set(852, 1209, out fLow, out fHigh),
                '8' => Set(852, 1336, out fLow, out fHigh),
                '9' => Set(852, 1477, out fLow, out fHigh),
                'C' or 'c' => Set(852, 1633, out fLow, out fHigh),

                '*' => Set(941, 1209, out fLow, out fHigh),
                '0' => Set(941, 1336, out fLow, out fHigh),
                '#' => Set(941, 1477, out fLow, out fHigh),
                'D' or 'd' => Set(941, 1633, out fLow, out fHigh),

                _ => false
            };

            static bool Set(double low, double high, out double l, out double h)
            { l = low; h = high; return true; }
        }

        /// <summary>
        /// Stops current playback and clears the buffer so the next digit starts fresh.
        /// Does not dispose the generator; it can be reused immediately.
        /// </summary>
        public void Reset()
        {
            lock (_lock)
            {
                if (_disposed) return;
                CloseDeviceCore();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                CloseDeviceCore();
            }
        }
    }
}