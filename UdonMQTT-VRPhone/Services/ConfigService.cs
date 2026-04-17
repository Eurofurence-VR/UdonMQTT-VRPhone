using System.IO;

namespace VRPhoneGUI.Services
{
    public class ConfigService
    {
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRPhoneCTRL");

        public static readonly string ConfigFilePath = Path.Combine(DataDir, "mqtt_config.json");

        /// <summary>Loads the VRPhone config (creates with defaults if missing).</summary>
        public VRPhoneController.Config LoadConfig()
        {
            Directory.CreateDirectory(DataDir);
            return VRPhoneController.Config.LoadOrCreateConfig(ConfigFilePath);
        }

        /// <summary>Persists the config to disk.</summary>
        public void SaveConfig(VRPhoneController.Config config)
        {
            Directory.CreateDirectory(DataDir);
            VRPhoneController.Config.SaveConfig(config, ConfigFilePath);
        }
    }
}
