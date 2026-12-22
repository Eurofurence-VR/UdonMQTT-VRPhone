using NAudio.Wave;

namespace VRPhoneController
{
    internal static class AudioDeviceHelper
    {
        public static void DumpAudioDevices()
        {
            Console.WriteLine("========== AUDIO PLAYBACK DEVICES ==========");
            Console.WriteLine("  (use device name in config, or leave empty for Windows default)");
            for (int i = 0; i < WaveOut.DeviceCount; i++)
            {
                var caps = WaveOut.GetCapabilities(i);
                Console.WriteLine($"  [OUT] {caps.ProductName}");
            }

            Console.WriteLine("========== AUDIO RECORDING DEVICES ==========");
            Console.WriteLine("  (use device name in config, or leave empty for Windows default)");
            for (int i = 0; i < WaveIn.DeviceCount; i++)
            {
                var caps = WaveIn.GetCapabilities(i);
                Console.WriteLine($"  [IN ] {caps.ProductName}");
            }

            Console.WriteLine("=============================================");
        }

        /// <summary>Whether a configured name stands for the Windows default device.</summary>
        public static bool IsDefault(string? deviceName)
            => string.IsNullOrWhiteSpace(deviceName) || deviceName.Equals("default", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Resolves a playback device name to a WaveOut device index.
        /// Returns -1 (Windows default) if <paramref name="deviceName"/> is null, empty, or "default".
        /// Matches by case-insensitive substring.
        /// </summary>
        public static int ResolvePlaybackIndex(string? deviceName)
        {
            if (IsDefault(deviceName))
                return -1;

            for (int i = 0; i < WaveOut.DeviceCount; i++)
            {
                var caps = WaveOut.GetCapabilities(i);
                if (caps.ProductName.Contains(deviceName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            Console.WriteLine($"[AUDIO] Warning: playback device '{deviceName}' not found, falling back to Windows default.");
            return -1;
        }

        /// <summary>
        /// Resolves a recording device name to a WaveIn device index.
        /// Returns -1 (Windows default) if <paramref name="deviceName"/> is null, empty, or "default".
        /// Matches by case-insensitive substring.
        /// </summary>
        public static int ResolveRecordingIndex(string? deviceName)
        {
            if (IsDefault(deviceName))
                return -1;

            for (int i = 0; i < WaveIn.DeviceCount; i++)
            {
                var caps = WaveIn.GetCapabilities(i);
                if (caps.ProductName.Contains(deviceName, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            Console.WriteLine($"[AUDIO] Warning: recording device '{deviceName}' not found, falling back to Windows default.");
            return -1;
        }

        public static string GetPlaybackName(int index)
        {
            if (index == -1) return "Windows Default";
            return index >= 0 && index < WaveOut.DeviceCount
                ? WaveOut.GetCapabilities(index).ProductName
                : "INVALID";
        }

        public static string GetRecordingName(int index)
        {
            if (index == -1) return "Windows Default";
            return index >= 0 && index < WaveIn.DeviceCount
                ? WaveIn.GetCapabilities(index).ProductName
                : "INVALID";
        }
    }
}