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
            Settings       = new SettingsViewModel(_configService);
            var config     = Settings.GetConfig();

            Status = new StatusViewModel(
                new MetricsService(),
                config.PrometheusMetricsHost ?? "127.0.0.1",
                config.PrometheusMetricsPort);

            // Keep the metrics endpoint in sync when settings change
            Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(SettingsViewModel.PrometheusMetricsHost)
                                   or nameof(SettingsViewModel.PrometheusMetricsPort))
                {
                    Status.UpdateEndpoint(Settings.PrometheusMetricsHost, Settings.PrometheusMetricsPort);
                }
            };

            _service = new VRPhoneService();

            Phonebook = new PhonebookViewModel(
                _configService,
                sendPhonebook:    () => _service.TriggerPhonebookPublishAsync(),
                isServiceRunning: () => IsRunning);

            _service.LogLine += line => Status.AddLogLine(line);

            _service.Started += (_, _) => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = true;
                ServiceStatus = "Running";
                Phonebook.SendPhonebookCommand.RaiseCanExecuteChanged();
            });

            _service.Stopped += (_, _) => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = false;
                ServiceStatus = "Stopped";
                Phonebook.SendPhonebookCommand.RaiseCanExecuteChanged();
            });

            _service.StartFailed += msg => Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning     = false;
                ServiceStatus = $"Failed: {msg}";
                Phonebook.SendPhonebookCommand.RaiseCanExecuteChanged();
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
        }
    }
}
