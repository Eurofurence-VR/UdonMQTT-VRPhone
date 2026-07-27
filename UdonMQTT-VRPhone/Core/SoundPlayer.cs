using NAudio.Wave;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace VRPhoneController
{
    /// <summary>
    /// Simple WAV/MP3 player with optional looping, output device selection via WaveOut.
    /// </summary>
    internal sealed class SoundPlayer : IDisposable
    {
        private readonly int _deviceNumber;
        private readonly object _lock = new object();

        private IWavePlayer? _loopOut;
        private WaveStream? _loopReader;

        private readonly ConcurrentDictionary<int, IWavePlayer> _oneShots = new();
        private int _nextOneShotId;

        public SoundPlayer(int deviceNumber)
        {
            _deviceNumber = deviceNumber;
        }

        public void PlayOnce(string? filePath, float volume = 1.0f)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;

            try
            {
                var reader = new AudioFileReader(filePath) { Volume = Clamp01(volume) };
                var wo = new WaveOutEvent { DeviceNumber = _deviceNumber };
                wo.Init(reader);

                int id = Interlocked.Increment(ref _nextOneShotId);
                _oneShots[id] = wo;

                wo.PlaybackStopped += (_, __) =>
                {
                    _oneShots.TryRemove(new KeyValuePair<int, IWavePlayer>(id, wo));
                    try { reader.Dispose(); } catch { }
                    try { wo.Dispose(); } catch { }
                };

                wo.Play();
            }
            catch
            { }
        }

        public void StartLoop(string? filePath, float volume = 1.0f)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;

            lock (_lock)
            {
                // If already looping same file, do nothing.
                if (_loopReader is AudioFileReader afr &&
                    string.Equals(afr.FileName, filePath, StringComparison.OrdinalIgnoreCase) &&
                    _loopOut != null)
                {
                    return;
                }

                StopLoop_NoLock();

                try
                {
                    var reader = new AudioFileReader(filePath) { Volume = Clamp01(volume) };
                    var loop = new LoopStream(reader);

                    var wo = new WaveOutEvent { DeviceNumber = _deviceNumber };
                    wo.Init(loop);

                    _loopReader = reader;
                    _loopOut = wo;
                    wo.Play();
                }
                catch
                {
                    StopLoop_NoLock();
                }
            }
        }

        public void StopLoop()
        {
            lock (_lock)
            {
                StopLoop_NoLock();
            }
        }

        public void SetLoopVolume(float volume)
        {
            lock (_lock)
            {
                if (_loopReader is AudioFileReader afr)
                    afr.Volume = Clamp01(volume);
            }
        }

        public void StopAll()
        {
            StopLoop();

            foreach (var id in _oneShots.Keys.ToArray())
            {
                if (_oneShots.TryRemove(id, out var stoppedWo))
                {
                    try { stoppedWo.Stop(); } catch { }
                    try { stoppedWo.Dispose(); } catch { }
                }
            }
        }

        private void StopLoop_NoLock()
        {
            try { _loopOut?.Stop(); } catch { }

            try { _loopOut?.Dispose(); } catch { }
            _loopOut = null;

            try { _loopReader?.Dispose(); } catch { }
            _loopReader = null;
        }

        private static float Clamp01(float v) => v < 0 ? 0 : (v > 1 ? 1 : v);

        public void Dispose()
        {
            StopAll();
        }

        /// <summary>Wraps a stream and loops it forever.</summary>
        private sealed class LoopStream : WaveStream
        {
            private readonly WaveStream _source;

            public LoopStream(WaveStream source) => _source = source;

            public override WaveFormat WaveFormat => _source.WaveFormat;
            public override long Length => long.MaxValue;

            public override long Position
            {
                get => _source.Position;
                set => _source.Position = value;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = _source.Read(buffer, offset, count);
                if (read == 0)
                {
                    _source.Position = 0;
                    read = _source.Read(buffer, offset, count);
                }
                return read;
            }
        }
    }
}