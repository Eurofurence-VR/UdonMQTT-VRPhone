using System.IO;
using System.Text.Json;

namespace VRPhoneGUI.Services
{
    public class ConfigService
    {
        private const string DefaultFolderName = "VRPhoneCTRL";
        private const string ConfigFileName    = "mqtt_config.json";

        /// <summary>
        /// Root directory for the config file and rotated log files. Defaults to
        /// <c>%LocalAppData%\VRPhoneCTRL</c>; overridable at startup via <c>--config-dir</c>.
        /// </summary>
        public static string DataDir { get; private set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DefaultFolderName);

        public static string ConfigFilePath => Path.Combine(DataDir, ConfigFileName);

        /// <summary>CLI config overrides (property name → value). Applied on load, never persisted.</summary>
        public static IReadOnlyDictionary<string, object?> Overrides { get; private set; }
            = new Dictionary<string, object?>();

        /// <summary>Overrides the data directory (config + logs). Call once at startup, before any load.</summary>
        public static void SetConfigDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            DataDir = Path.GetFullPath(dir);
            Directory.CreateDirectory(DataDir);
        }

        /// <summary>Registers CLI config overrides. Call once at startup, before any load.</summary>
        public static void SetOverrides(IReadOnlyDictionary<string, object?>? overrides)
            => Overrides = overrides ?? new Dictionary<string, object?>();

        /// <summary>Loads the VRPhone config (creating defaults if missing), then applies CLI overrides.</summary>
        public VRPhoneController.Config LoadConfig()
        {
            Directory.CreateDirectory(DataDir);
            var config = VRPhoneController.Config.LoadOrCreateConfig(ConfigFilePath);
            if (Overrides.Count > 0)
                ConfigOverrides.Apply(config, Overrides);
            return config;
        }

        /// <summary>
        /// Persists the config to disk. CLI overrides are NOT written: the on-disk values for any
        /// overridden property are restored before saving, so command-line overrides stay transient.
        /// </summary>
        public void SaveConfig(VRPhoneController.Config config)
        {
            Directory.CreateDirectory(DataDir);

            if (Overrides.Count > 0)
            {
                var baseline = VRPhoneController.Config.LoadOrCreateConfig(ConfigFilePath);
                var toSave = Clone(config);
                ConfigOverrides.Restore(toSave, baseline, Overrides.Keys);
                VRPhoneController.Config.SaveConfig(toSave, ConfigFilePath);
            }
            else
            {
                VRPhoneController.Config.SaveConfig(config, ConfigFilePath);
            }
        }

        private static VRPhoneController.Config Clone(VRPhoneController.Config c)
            => JsonSerializer.Deserialize<VRPhoneController.Config>(JsonSerializer.Serialize(c))!;
    }
}
