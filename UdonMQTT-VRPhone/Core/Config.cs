using System.IO;
using System.Text.Json;

namespace VRPhoneController
{
    public class PhonebookEntry
    {
        public string Name   { get; set; } = "";
        public string Number { get; set; } = "";
    }

    public class Config
    {
        public string? BrokerAddress { get; set; }
        public int Port { get; set; }
        public string? IngameBaseTopic { get; set; }

        // ---- Ingame config
        public string PlayerName { get; set; } = "VR Phone"; // used for display and as part of MQTT topic as md5hash of name, e.g. "udonmqtt/vrphone/5d41402abc4b2a76b9719d911017c592" (for "hello")
        public bool RequireDiscoveredPhone { get; set; }     // reject inbound INVITEs (480) and defer SIP registration until an ingame phone is discovery-matched
        // ---- SIP (SIPSorcery)
        public string? SipServer { get; set; }           // hostname/IP of your PBX (e.g. "pbx.local" or "1.2.3.4")
        public int SipPort { get; set; }                 // typically 5060 (UDP/TCP) or 5061 (TLS)
        public string? SipDomain { get; set; }           // SIP domain/realm (often same as SipServer)
        public string? SipDisplayName { get; set; }      // caller ID name shown to callee
        public string? SipUsername { get; set; }         // extension/user
        public string? SipPassword { get; set; }
        public bool SipUseTls { get; set; }              // SIP over TLS (not media SRTP)
        public string? SipLocalAddress { get; set; }     // local IP to bind SIP socket, null = all interfaces
        public int SipLocalPort { get; set; }            // local listen port for SIP, 0 = OS choose

        // ---- Audio devices (SIPSorceryMedia.Windows)
        // Empty string or "default" uses the Windows default device.
        // Set to a device name (or substring) to select a specific device.
        public string AudioPlaybackDevice { get; set; } = "";
        public string AudioRecordingDevice { get; set; } = "";


        /// ---- Sound files (optional, can be left blank to disable)
        public string RingingFile { get; set; }        // loop while waiting (180)
        public string RingtoneFile { get; set; } // loop while incoming is pending
        public string HangupFile { get; set; }          // one-shot on ended
        public float SoundVolume { get; set; } = 0.8f;

        public string? Username { get; set; }
        public string? Password { get; set; }
        public bool UseTLS { get; set; }
        public bool AllowUntrustedCert { get; set; }
        public bool IgnoreCertErrors { get; set; }
        public string? PrometheusMetricsHost { get; set; }
        public int PrometheusMetricsPort { get; set; }
        public bool DebugMode { get; set; }
        public bool AutoStartOnLaunch { get; set; }
        public bool LogsToMqtt { get; set; }             // mirror console logs to "<baseTopic>/logs"

        // ---- Conference (ConfBridge via FreePBX)
        public bool ConferenceEnabled { get; set; } = true;          // allow startconference command
        public string ConferenceRoom { get; set; } = "";             // ConfBridge extension, e.g. "9000"
        public string ConferenceInviteExtension { get; set; } = ""; // dial prefix, e.g. "*confstart"

        // ---- Phonebook
        public List<PhonebookEntry> PhonebookEntries { get; set; } = new();
        public string? PhonebookHttpHost { get; set; }   // localhost HTTP server the ingame prop downloads the phonebook from
        public int PhonebookHttpPort { get; set; }

        /// <summary>
        /// Settings a running VRPhoneManager can take over live via ApplyConfig.
        /// Everything else requires a service restart to take effect.
        /// </summary>
        public static readonly HashSet<string> HotProperties = new()
        {
            nameof(RingingFile), nameof(RingtoneFile), nameof(HangupFile), nameof(SoundVolume),
            nameof(DebugMode), nameof(LogsToMqtt), nameof(SipDisplayName),
            nameof(ConferenceEnabled), nameof(ConferenceRoom), nameof(ConferenceInviteExtension),
            nameof(PhonebookEntries),
        };

        /// <summary>Settings that only affect the GUI application itself, never the running service.</summary>
        public static readonly HashSet<string> GuiOnlyProperties = new()
        {
            nameof(AutoStartOnLaunch),
        };

        public Config Clone()
            => JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(this))!;

        /// <summary>Names of public properties whose values differ between the two configs.</summary>
        public static List<string> Diff(Config a, Config b)
        {
            var changed = new List<string>();
            foreach (var prop in typeof(Config).GetProperties(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                string va = JsonSerializer.Serialize(prop.GetValue(a));
                string vb = JsonSerializer.Serialize(prop.GetValue(b));
                if (va != vb) changed.Add(prop.Name);
            }
            return changed;
        }

        /// <summary>
        /// Central place for all default values.
        /// When adding new config properties, define their defaults here.
        /// </summary>
        private static Config CreateDefaultConfig()
        {
            return new Config
            {
                BrokerAddress = "localhost",
                Port = 1883,
                IngameBaseTopic = "udonmqtt/vrphone",

                // ---- Ingame defaults
                PlayerName = "VR Phone",
                RequireDiscoveredPhone = false,

                // ---- SIP defaults
                SipServer = "localhost",
                SipPort = 5060,
                SipDomain = "localhost",
                SipDisplayName = "VRPhone",
                SipUsername = "",
                SipPassword = "",
                SipUseTls = false,
                SipLocalAddress = "0.0.0.0",
                SipLocalPort = 0,

                // ---- Audio defaults
                AudioPlaybackDevice = "",
                AudioRecordingDevice = "",
                RingingFile = "",
                RingtoneFile = "",
                HangupFile = "",

                // ---- MQTT defaults
                Username = "vrphone",
                Password = "vrphone",
                UseTLS = false,
                AllowUntrustedCert = false,
                IgnoreCertErrors = false,

                // ---- Prometheus metrics defaults
                PrometheusMetricsHost = "127.0.0.1",
                PrometheusMetricsPort = 9185,

                // ---- Debug
                DebugMode = false,
                AutoStartOnLaunch = false,
                LogsToMqtt = false,

                // ---- Conference
                ConferenceEnabled = true,
                ConferenceRoom = "4444",
                ConferenceInviteExtension = "VRPH",

                // ---- Phonebook
                PhonebookEntries = new List<PhonebookEntry>(),
                PhonebookHttpHost = "127.0.0.1",
                PhonebookHttpPort = 9186
            };
        }

        public static Config LoadOrCreateConfig(string configFilePath)
        {
            Config? config = null;

            if (File.Exists(configFilePath))
            {
                string json;
                try
                {
                    json = File.ReadAllText(configFilePath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CONFIG] Failed to read config file: {ex.Message}");
                    json = "";
                }

                if (!string.IsNullOrWhiteSpace(json))
                {
                    // Attempt 1: standard deserialization
                    try
                    {
                        config = JsonSerializer.Deserialize<Config>(json);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CONFIG] Standard parse failed: {ex.Message}");
                    }

                    // Attempt 2: property-by-property, skipping broken values
                    if (config == null)
                    {
                        Console.WriteLine("[CONFIG] Attempting property-by-property parse, broken values will use defaults...");
                        config = ParsePropertyByProperty(json);
                    }
                }
            }

            var defaultConfig = CreateDefaultConfig();

            // If file doesn't exist or couldn't be parsed: create full default config
            if (config == null)
            {
                config = defaultConfig;
                SaveConfig(config, configFilePath);
                Console.WriteLine("Default MQTT config created at: " + configFilePath);
                return config;
            }

            // Merge: fill missing/zero/empty values from defaults (for new settings)
            bool changed = false;

            if (string.IsNullOrWhiteSpace(config.BrokerAddress))
            {
                config.BrokerAddress = defaultConfig.BrokerAddress;
                changed = true;
            }

            if (config.Port == 0)
            {
                config.Port = defaultConfig.Port;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.IngameBaseTopic))
            {
                config.IngameBaseTopic = defaultConfig.IngameBaseTopic;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.PlayerName))
            {
                config.PlayerName = defaultConfig.PlayerName;
                changed = true;
            }

            // ---- SIP
            if (string.IsNullOrWhiteSpace(config.SipServer))
            {
                config.SipServer = defaultConfig.SipServer;
                changed = true;
            }

            if (config.SipPort == 0)
            {
                config.SipPort = defaultConfig.SipPort;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.SipDomain))
            {
                config.SipDomain = defaultConfig.SipDomain;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.SipDisplayName))
            {
                config.SipDisplayName = defaultConfig.SipDisplayName;
                changed = true;
            }

            // SipUsername / SipPassword: empty string is a valid default, no merge needed
            // SipUseTls: boolean, false is a valid default, no merge needed
            // SipLocalPort: 0 means OS-chosen, valid default, no merge needed

            if (string.IsNullOrWhiteSpace(config.SipLocalAddress))
            {
                config.SipLocalAddress = defaultConfig.SipLocalAddress;
                changed = true;
            }

            // AudioPlaybackDevice / AudioRecordingDevice: empty string is valid (uses default device)
            // RingingFile / RingtoneFile / HangupFile: empty string means disabled, valid default

            if (config.SoundVolume <= 0f)
            {
                config.SoundVolume = defaultConfig.SoundVolume;
                changed = true;
            }

            // ---- MQTT auth
            if (string.IsNullOrWhiteSpace(config.Username))
            {
                config.Username = defaultConfig.Username;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.Password))
            {
                config.Password = defaultConfig.Password;
                changed = true;
            }

            // Booleans: false is a valid default, no special merge logic needed
            // UseTLS, AllowUntrustedCert, IgnoreCertErrors, DebugMode are left as-is.

            if (string.IsNullOrWhiteSpace(config.PrometheusMetricsHost))
            {
                config.PrometheusMetricsHost = defaultConfig.PrometheusMetricsHost;
                changed = true;
            }

            if (config.PrometheusMetricsPort == 0)
            {
                config.PrometheusMetricsPort = defaultConfig.PrometheusMetricsPort;
                changed = true;
            }

            if (config.PhonebookEntries == null)
            {
                config.PhonebookEntries = new List<PhonebookEntry>();
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(config.PhonebookHttpHost))
            {
                config.PhonebookHttpHost = defaultConfig.PhonebookHttpHost;
                changed = true;
            }

            if (config.PhonebookHttpPort == 0)
            {
                config.PhonebookHttpPort = defaultConfig.PhonebookHttpPort;
                changed = true;
            }

            if (changed)
            {
                SaveConfig(config, configFilePath);
                Console.WriteLine("Config updated with new default values at: " + configFilePath);
            }

            return config;
        }

        public static Config SaveConfig(Config config, string configFilePath)
        {
            string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configFilePath, json);
            return config;
        }

        /// <summary>
        /// Last-resort parser: starts from defaults and overwrites each property individually,
        /// skipping any value that fails to read.
        /// </summary>
        private static Config ParsePropertyByProperty(string json)
        {
            var config = CreateDefaultConfig();

            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                root = doc.RootElement.Clone();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CONFIG] JSON structure is completely unparseable, using full defaults: {ex.Message}");
                return config;
            }

            TryRead(root, "BrokerAddress", e => config.BrokerAddress = e.GetString());
            TryRead(root, "Port", e => config.Port = e.GetInt32());
            TryRead(root, "IngameBaseTopic", e => config.IngameBaseTopic = e.GetString());
            TryRead(root, "PlayerName", e => config.PlayerName = e.GetString() ?? config.PlayerName);
            TryRead(root, "RequireDiscoveredPhone", e => config.RequireDiscoveredPhone = e.GetBoolean());
            TryRead(root, "SipServer", e => config.SipServer = e.GetString());
            TryRead(root, "SipPort", e => config.SipPort = e.GetInt32());
            TryRead(root, "SipDomain", e => config.SipDomain = e.GetString());
            TryRead(root, "SipDisplayName", e => config.SipDisplayName = e.GetString());
            TryRead(root, "SipUsername", e => config.SipUsername = e.GetString());
            TryRead(root, "SipPassword", e => config.SipPassword = e.GetString());
            TryRead(root, "SipUseTls", e => config.SipUseTls = e.GetBoolean());
            TryRead(root, "SipLocalAddress", e => config.SipLocalAddress = e.GetString());
            TryRead(root, "SipLocalPort", e => config.SipLocalPort = e.GetInt32());
            TryRead(root, "AudioPlaybackDevice", e => config.AudioPlaybackDevice = e.GetString() ?? config.AudioPlaybackDevice);
            TryRead(root, "AudioRecordingDevice", e => config.AudioRecordingDevice = e.GetString() ?? config.AudioRecordingDevice);
            TryRead(root, "RingingFile", e => config.RingingFile = e.GetString() ?? config.RingingFile);
            TryRead(root, "RingtoneFile", e => config.RingtoneFile = e.GetString() ?? config.RingtoneFile);
            TryRead(root, "HangupFile", e => config.HangupFile = e.GetString() ?? config.HangupFile);
            TryRead(root, "SoundVolume", e => config.SoundVolume = e.GetSingle());
            TryRead(root, "Username", e => config.Username = e.GetString());
            TryRead(root, "Password", e => config.Password = e.GetString());
            TryRead(root, "UseTLS", e => config.UseTLS = e.GetBoolean());
            TryRead(root, "AllowUntrustedCert", e => config.AllowUntrustedCert = e.GetBoolean());
            TryRead(root, "IgnoreCertErrors", e => config.IgnoreCertErrors = e.GetBoolean());
            TryRead(root, "PrometheusMetricsHost", e => config.PrometheusMetricsHost = e.GetString());
            TryRead(root, "PrometheusMetricsPort", e => config.PrometheusMetricsPort = e.GetInt32());
            TryRead(root, "DebugMode", e => config.DebugMode = e.GetBoolean());
            TryRead(root, "AutoStartOnLaunch", e => config.AutoStartOnLaunch = e.GetBoolean());
            TryRead(root, "LogsToMqtt", e => config.LogsToMqtt = e.GetBoolean());
            TryRead(root, "ConferenceEnabled", e => config.ConferenceEnabled = e.GetBoolean());
            TryRead(root, "ConferenceRoom", e => config.ConferenceRoom = e.GetString() ?? config.ConferenceRoom);
            TryRead(root, "ConferenceInviteExtension", e => config.ConferenceInviteExtension = e.GetString() ?? config.ConferenceInviteExtension);
            TryRead(root, "PhonebookEntries", e =>
            {
                var entries = JsonSerializer.Deserialize<List<PhonebookEntry>>(e.GetRawText());
                if (entries != null) config.PhonebookEntries = entries;
            });
            TryRead(root, "PhonebookHttpHost", e => config.PhonebookHttpHost = e.GetString());
            TryRead(root, "PhonebookHttpPort", e => config.PhonebookHttpPort = e.GetInt32());

            return config;
        }

        private static void TryRead(JsonElement root, string propertyName, Action<JsonElement> apply)
        {
            try
            {
                if (root.TryGetProperty(propertyName, out var element))
                    apply(element);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CONFIG] Skipping broken value for '{propertyName}': {ex.Message}");
            }
        }
    }
}
