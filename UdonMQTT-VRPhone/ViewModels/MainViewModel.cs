using VRPhoneGUI.Services;
using Application = System.Windows.Application;

namespace VRPhoneGUI.ViewModels
{
    public class MainViewModel : ViewModelBase, IDisposable
    {
        private readonly ConfigService  _configService;
        private readonly VRPhoneService _service;

        public SettingsViewModel  Settings  { get; }
        public StatusViewModel    Status    { get; }
        public PhonebookViewModel Phonebook { get; }
        public UpdateViewModel    Update    { get; }

        // ── Service control ───────────────────────────────────────────────────
        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (SetField(ref _isRunning, value))
                {
                    StartCommand.RaiseCanExecuteChanged();
                    StopCommand.RaiseCanExecuteChanged();
                }
            }
        }

        private string _serviceStatus = "Stopped";
        public string ServiceStatus
        {
            get => _serviceStatus;
            private set => SetField(ref _serviceStatus, value);
        }

        // ── Commands ──────────────────────────────────────────────────────────
        public RelayCommand StartCommand { get; }
        public RelayCommand StopCommand  { get; }

        public MainViewModel()
        {
            _configService = new ConfigService();
            _service       = new VRPhoneService();
            Settings       = new SettingsViewModel(_configService, _service);
            var config     = Settings.GetConfig();

            Status = new StatusViewModel(() => IsRunning, _service.SeatPhone);

            Phonebook = new PhonebookViewModel(_configService);

            Update = new UpdateViewModel(() => Settings.CheckForUpdates);
            Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.CheckForUpdates)) Update.OnSettingChanged();
            };

            _service.LogLine += line => Status.AddLogLine(line);

            _service.Started += (_, _) => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = true;
                ServiceStatus = "Running";
            });

            _service.Stopped += (_, _) => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = false;
                ServiceStatus = "Stopped";
            });

            _service.StartFailed += msg => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = false;
                ServiceStatus = $"Failed: {msg}";
            });

            StartCommand = new RelayCommand(Start, () => !IsRunning);
            StopCommand  = new RelayCommand(Stop,  () =>  IsRunning);

            if (config.AutoStartOnLaunch)
                Start();
        }

        private void Start()
        {
            try
            {
                ServiceStatus = "Starting\u2026";
                _service.Start(Settings.GetConfig());
            }
            catch (Exception ex)
            {
                ServiceStatus = $"Failed: {ex.Message}";
            }
        }

        private void Stop()
        {
            ServiceStatus = "Stopping\u2026";
            _service.Stop();
        }

        public void Dispose()
        {
            _service.Dispose();
            Status.Dispose();
            Update.Dispose();
        }
    }
}
