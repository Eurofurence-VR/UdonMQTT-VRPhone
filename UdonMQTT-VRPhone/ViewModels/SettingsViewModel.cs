using System.IO;
using VRPhoneGUI.Services;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace VRPhoneGUI.ViewModels
{
    public class SettingsViewModel : ViewModelBase
    {
        private readonly ConfigService _configService;
        private readonly VRPhoneService _service;
        private VRPhoneController.Config _config;

        // ── Status ────────────────────────────────────────────────────────────
        private bool _hasUnsavedChanges;
        public bool HasUnsavedChanges
        {
            get => _hasUnsavedChanges;
            private set => SetField(ref _hasUnsavedChanges, value);
        }

        private string _statusMessage = "";
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetField(ref _statusMessage, value);
        }

        private string _restartPendingSummary = "";
        public string RestartPendingSummary
        {
            get => _restartPendingSummary;
            private set
            {
                if (SetField(ref _restartPendingSummary, value))
                    OnPropertyChanged(nameof(IsRestartPending));
            }
        }
        public bool IsRestartPending => !string.IsNullOrEmpty(_restartPendingSummary);

        private readonly HashSet<string> _changedProperties = new();
        public IReadOnlySet<string> ChangedProperties => _changedProperties;
        public int UnsavedCount => _changedProperties.Count;
        public string ChangedSummary => _changedProperties.Count == 0 ? "" :
            $"Unsaved changes ({_changedProperties.Count}):\n" +
            string.Join("\n", _changedProperties.OrderBy(p => p).Select(p => $"  \u2022 {p}"));

        // ── MQTT Connection ───────────────────────────────────────────────────
        public string BrokerAddress
        {
            get => _config.BrokerAddress ?? "";
            set { _config.BrokerAddress = value; OnPropertyChanged(); Dirty(); }
        }
        public int Port
        {
            get => _config.Port;
            set { _config.Port = value; OnPropertyChanged(); Dirty(); }
        }
        public string Username
        {
            get => _config.Username ?? "";
            set { _config.Username = value; OnPropertyChanged(); Dirty(); }
        }
        public string Password
        {
            get => _config.Password ?? "";
            set { _config.Password = value; OnPropertyChanged(); Dirty(); }
        }
        public bool UseTLS
        {
            get => _config.UseTLS;
            set { _config.UseTLS = value; OnPropertyChanged(); Dirty(); }
        }
        public bool AllowUntrustedCert
        {
            get => _config.AllowUntrustedCert;
            set { _config.AllowUntrustedCert = value; OnPropertyChanged(); Dirty(); }
        }
        public bool IgnoreCertErrors
        {
            get => _config.IgnoreCertErrors;
            set { _config.IgnoreCertErrors = value; OnPropertyChanged(); Dirty(); }
        }

        // ── VRPhone / Topics ──────────────────────────────────────────────────
        public string IngameBaseTopic
        {
            get => _config.IngameBaseTopic ?? "";
            set { _config.IngameBaseTopic = value; OnPropertyChanged(); Dirty(); }
        }
        public string PlayerName
        {
            get => _config.PlayerName ?? "";
            set { _config.PlayerName = value; OnPropertyChanged(); Dirty(); }
        }
        public bool RequireDiscoveredPhone
        {
            get => _config.RequireDiscoveredPhone;
            set { _config.RequireDiscoveredPhone = value; OnPropertyChanged(); Dirty(); }
        }
        public bool AutoSeatPhone
        {
            get => _config.AutoSeatPhone;
            set { _config.AutoSeatPhone = value; OnPropertyChanged(); Dirty(); }
        }

        // ── SIP ───────────────────────────────────────────────────────────────
        public string SipServer
        {
            get => _config.SipServer ?? "";
            set { _config.SipServer = value; OnPropertyChanged(); Dirty(); }
        }
        public string SipDomain
        {
            get => _config.SipDomain ?? "";
            set { _config.SipDomain = value; OnPropertyChanged(); Dirty(); }
        }
        public string SipDisplayName
        {
            get => _config.SipDisplayName ?? "";
            set { _config.SipDisplayName = value; OnPropertyChanged(); Dirty(); }
        }
        public string SipUsername
        {
            get => _config.SipUsername ?? "";
            set { _config.SipUsername = value; OnPropertyChanged(); Dirty(); }
        }
        public string SipPassword
        {
            get => _config.SipPassword ?? "";
            set { _config.SipPassword = value; OnPropertyChanged(); Dirty(); }
        }
        public string SipLocalAddress
        {
            get => _config.SipLocalAddress ?? "";
            set { _config.SipLocalAddress = value; OnPropertyChanged(); Dirty(); }
        }
        public int SipLocalPort
        {
            get => _config.SipLocalPort;
            set { _config.SipLocalPort = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Audio ─────────────────────────────────────────────────────────────
        public string AudioPlaybackDevice
        {
            get => string.IsNullOrEmpty(_config.AudioPlaybackDevice) ? "(default)" : _config.AudioPlaybackDevice;
            set { _config.AudioPlaybackDevice = value == "(default)" ? "" : (value ?? ""); OnPropertyChanged(); Dirty(); }
        }
        public string AudioRecordingDevice
        {
            get => string.IsNullOrEmpty(_config.AudioRecordingDevice) ? "(default)" : _config.AudioRecordingDevice;
            set { _config.AudioRecordingDevice = value == "(default)" ? "" : (value ?? ""); OnPropertyChanged(); Dirty(); }
        }
        public string RingingFile
        {
            get => _config.RingingFile ?? "";
            set { _config.RingingFile = value; OnPropertyChanged(); Dirty(); }
        }
        public string RingtoneFile
        {
            get => _config.RingtoneFile ?? "";
            set { _config.RingtoneFile = value; OnPropertyChanged(); Dirty(); }
        }
        public string HangupFile
        {
            get => _config.HangupFile ?? "";
            set { _config.HangupFile = value; OnPropertyChanged(); Dirty(); }
        }
        public string SoundVolume
        {
            get => _config.SoundVolume.ToString("F2");
            set
            {
                if (float.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float f))
                {
                    _config.SoundVolume = Math.Clamp(f, 0f, 1f);
                    OnPropertyChanged();
                    Dirty();
                }
            }
        }

        // ── Conference ────────────────────────────────────────────────────────
        public bool ConferenceEnabled
        {
            get => _config.ConferenceEnabled;
            set { _config.ConferenceEnabled = value; OnPropertyChanged(); Dirty(); }
        }
        public string ConferenceRoom
        {
            get => _config.ConferenceRoom ?? "";
            set { _config.ConferenceRoom = value; OnPropertyChanged(); Dirty(); }
        }
        public string ConferenceInviteExtension
        {
            get => _config.ConferenceInviteExtension ?? "";
            set { _config.ConferenceInviteExtension = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Phonebook ─────────────────────────────────────────────────────────
        public string PhonebookHttpHost
        {
            get => _config.PhonebookHttpHost ?? "";
            set { _config.PhonebookHttpHost = value; OnPropertyChanged(); Dirty(); }
        }
        public int PhonebookHttpPort
        {
            get => _config.PhonebookHttpPort;
            set { _config.PhonebookHttpPort = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Monitoring ────────────────────────────────────────────────────────
        public string PrometheusMetricsHost
        {
            get => _config.PrometheusMetricsHost ?? "";
            set { _config.PrometheusMetricsHost = value; OnPropertyChanged(); Dirty(); }
        }
        public int PrometheusMetricsPort
        {
            get => _config.PrometheusMetricsPort;
            set { _config.PrometheusMetricsPort = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Debug ─────────────────────────────────────────────────────────────
        public bool DebugMode
        {
            get => _config.DebugMode;
            set { _config.DebugMode = value; OnPropertyChanged(); Dirty(); }
        }

        public bool LogsToMqtt
        {
            get => _config.LogsToMqtt;
            set { _config.LogsToMqtt = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Application ───────────────────────────────────────────────────────
        public bool AutoStartOnLaunch
        {
            get => _config.AutoStartOnLaunch;
            set { _config.AutoStartOnLaunch = value; OnPropertyChanged(); Dirty(); }
        }
        public bool CheckForUpdates
        {
            get => _config.CheckForUpdates;
            set { _config.CheckForUpdates = value; OnPropertyChanged(); Dirty(); }
        }

        // ── Available audio device lists ──────────────────────────────────────
        public List<string> PlaybackDeviceOptions  { get; } = new();
        public List<string> RecordingDeviceOptions { get; } = new();

        // ── Commands ──────────────────────────────────────────────────────────
        public RelayCommand SaveCommand           { get; }
        public RelayCommand ReloadCommand         { get; }
        public RelayCommand ResetDefaultsCommand  { get; }
        public RelayCommand RestartServiceCommand { get; }

        public SettingsViewModel(ConfigService configService, VRPhoneService service)
        {
            _configService = configService;
            _service       = service;
            _config        = configService.LoadConfig();

            // A stopped service has no pending-restart state; the next Start picks up
            // the latest saved config anyway.
            _service.Stopped += (_, _) => RestartPendingSummary = "";

            // Populate audio device lists for ComboBox hint
            try
            {
                PlaybackDeviceOptions.Add("(default)");
                for (int i = 0; i < NAudio.Wave.WaveOut.DeviceCount; i++)
                    PlaybackDeviceOptions.Add(NAudio.Wave.WaveOut.GetCapabilities(i).ProductName);
            }
            catch { /* no devices or COM issue */ }

            try
            {
                RecordingDeviceOptions.Add("(default)");
                for (int i = 0; i < NAudio.Wave.WaveIn.DeviceCount; i++)
                    RecordingDeviceOptions.Add(NAudio.Wave.WaveIn.GetCapabilities(i).ProductName);
            }
            catch { /* no devices */ }

            SaveCommand           = new RelayCommand(Save);
            ReloadCommand         = new RelayCommand(Reload);
            ResetDefaultsCommand  = new RelayCommand(ResetDefaults);
            RestartServiceCommand = new RelayCommand(RestartService, () => _service.IsRunning);
        }

        public VRPhoneController.Config GetConfig() => _config;

        private void Dirty([System.Runtime.CompilerServices.CallerMemberName] string propName = "")
        {
            if (!string.IsNullOrEmpty(propName))
                _changedProperties.Add(propName);
            HasUnsavedChanges = _changedProperties.Count > 0;
            StatusMessage     = "";
            OnPropertyChanged(nameof(ChangedProperties));
            OnPropertyChanged(nameof(UnsavedCount));
            OnPropertyChanged(nameof(ChangedSummary));
        }

        private void Save()
        {
            _configService.SaveConfig(_config);
            _changedProperties.Clear();
            HasUnsavedChanges = false;
            OnPropertyChanged(nameof(ChangedProperties));
            OnPropertyChanged(nameof(UnsavedCount));
            OnPropertyChanged(nameof(ChangedSummary));

            var running = _service.RunningConfig;
            if (running == null)
            {
                RestartPendingSummary = "";
                StatusMessage = "Saved.";
                return;
            }

            // Diff against the running manager's snapshot: hot settings apply live,
            // the rest stays pending until the service is restarted.
            var diff = VRPhoneController.Config.Diff(running, _config)
                .Where(p => !VRPhoneController.Config.GuiOnlyProperties.Contains(p))
                .ToList();
            var hot     = diff.Where(p => VRPhoneController.Config.HotProperties.Contains(p)).ToList();
            var restart = diff.Where(p => !VRPhoneController.Config.HotProperties.Contains(p)).ToList();

            if (hot.Count > 0)
                _service.ApplyHotConfig(_config);

            RestartPendingSummary = restart.Count == 0 ? "" :
                "Service restart required for: " + string.Join(", ", restart);
            StatusMessage = hot.Count > 0 ? $"Saved, {hot.Count} setting(s) applied live." : "Saved.";
        }

        private void RestartService()
        {
            RestartPendingSummary = "";
            StatusMessage = "Restarting service…";
            _service.Restart(_config);
        }

        private void Reload()
        {
            _config = _configService.LoadConfig();
            _changedProperties.Clear();
            RefreshAllBindings();
            HasUnsavedChanges = false;
            StatusMessage     = "Configuration reloaded from disk.";
        }

        private void ResetDefaults()
        {
            var result = MessageBox.Show(
                "Reset all settings to their default values?\nUnsaved changes will be lost.",
                "Reset Defaults",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return;

            string tmp = Path.GetTempFileName();
            try   { _config = VRPhoneController.Config.LoadOrCreateConfig(tmp); }
            finally { try { File.Delete(tmp); } catch { } }

            _changedProperties.Clear();
            foreach (var prop in GetType().GetProperties())
                _changedProperties.Add(prop.Name);

            RefreshAllBindings();
            HasUnsavedChanges = true;
            StatusMessage     = "Defaults applied — click Save to persist.";
        }

        private void RefreshAllBindings()
        {
            foreach (var prop in GetType().GetProperties())
                OnPropertyChanged(prop.Name);
        }
    }
}
