using System.Collections.ObjectModel;
using System.Windows.Threading;
using VRPhoneGUI.Services;
using Application = System.Windows.Application;

namespace VRPhoneGUI.ViewModels
{
    public class StatusViewModel : ViewModelBase, IDisposable
    {
        private readonly MetricsService _metricsService;
        private readonly DispatcherTimer _timer;
        private string _metricsHost;
        private int _metricsPort;
        private const int MaxLogLines = 500;

        // ── Availability ──────────────────────────────────────────────────────
        private bool _metricsAvailable;
        public bool MetricsAvailable
        {
            get => _metricsAvailable;
            private set => SetField(ref _metricsAvailable, value);
        }

        // ── Status gauges ─────────────────────────────────────────────────────
        private bool _mqttConnected;
        public bool MqttConnected { get => _mqttConnected; private set => SetField(ref _mqttConnected, value); }

        private bool _sipRegistered;
        public bool SipRegistered { get => _sipRegistered; private set => SetField(ref _sipRegistered, value); }

        private bool _audioDeviceAvailable;
        public bool AudioDeviceAvailable { get => _audioDeviceAvailable; private set => SetField(ref _audioDeviceAvailable, value); }

        private bool _callActive;
        public bool CallActive { get => _callActive; private set => SetField(ref _callActive, value); }

        private string _callState = "unknown";
        public string CallState { get => _callState; private set => SetField(ref _callState, value); }

        // ── Counters ──────────────────────────────────────────────────────────
        private long _mqttPublished;
        public long MqttPublished { get => _mqttPublished; private set => SetField(ref _mqttPublished, value); }

        private long _mqttReceived;
        public long MqttReceived { get => _mqttReceived; private set => SetField(ref _mqttReceived, value); }

        private long _mqttConnectionChanges;
        public long MqttConnectionChanges { get => _mqttConnectionChanges; private set => SetField(ref _mqttConnectionChanges, value); }

        private long _sipInviteIn;
        public long SipInviteIn { get => _sipInviteIn; private set => SetField(ref _sipInviteIn, value); }

        private long _sipInviteOut;
        public long SipInviteOut { get => _sipInviteOut; private set => SetField(ref _sipInviteOut, value); }

        private long _sipInviteRejectedBusy;
        public long SipInviteRejectedBusy { get => _sipInviteRejectedBusy; private set => SetField(ref _sipInviteRejectedBusy, value); }

        private long _callsStarted;
        public long CallsStarted { get => _callsStarted; private set => SetField(ref _callsStarted, value); }

        private long _callsEnded;
        public long CallsEnded { get => _callsEnded; private set => SetField(ref _callsEnded, value); }

        private long _dtmfSent;
        public long DtmfSent { get => _dtmfSent; private set => SetField(ref _dtmfSent, value); }

        private long _dtmfReceived;
        public long DtmfReceived { get => _dtmfReceived; private set => SetField(ref _dtmfReceived, value); }

        private long _audioDeviceLost;
        public long AudioDeviceLost { get => _audioDeviceLost; private set => SetField(ref _audioDeviceLost, value); }

        private long _errors;
        public long Errors { get => _errors; private set => SetField(ref _errors, value); }

        private double _uptimeSeconds;
        public double UptimeSeconds { get => _uptimeSeconds; private set => SetField(ref _uptimeSeconds, value); }

        private double _lastCallDurationSeconds;
        public double LastCallDurationSeconds { get => _lastCallDurationSeconds; private set => SetField(ref _lastCallDurationSeconds, value); }

        // ── Log ───────────────────────────────────────────────────────────────
        public ObservableCollection<string> LogLines { get; } = new();

        private bool _autoScroll = true;
        public bool AutoScroll { get => _autoScroll; set => SetField(ref _autoScroll, value); }

        // ── Commands ──────────────────────────────────────────────────────────
        public RelayCommand ClearLogCommand  { get; }
        public RelayCommand RefreshNowCommand { get; }

        public StatusViewModel(MetricsService metricsService, string metricsHost, int metricsPort)
        {
            _metricsService = metricsService;
            _metricsHost    = metricsHost;
            _metricsPort    = metricsPort;

            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _timer.Tick += async (_, _) => await RefreshMetricsAsync();
            _timer.Start();

            ClearLogCommand   = new RelayCommand(() => LogLines.Clear());
            RefreshNowCommand = new RelayCommand(async () => await RefreshMetricsAsync());
        }

        /// <summary>Called by MainViewModel when the service emits a console line.</summary>
        public void AddLogLine(string line)
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                LogLines.Add(line);
                while (LogLines.Count > MaxLogLines)
                    LogLines.RemoveAt(0);
            });
        }

        /// <summary>Updates the Prometheus endpoint when settings change.</summary>
        public void UpdateEndpoint(string host, int port)
        {
            _metricsHost = host;
            _metricsPort = port;
        }

        private async Task RefreshMetricsAsync()
        {
            var snap = await _metricsService.FetchAsync(_metricsHost, _metricsPort).ConfigureAwait(false);

            Application.Current.Dispatcher.Invoke(() =>
            {
                MetricsAvailable = snap.Available;
                if (!snap.Available) return;

                MqttConnected          = snap.MqttConnected;
                SipRegistered          = snap.SipRegistered;
                AudioDeviceAvailable   = snap.AudioDeviceAvailable;
                CallActive             = snap.CallActive;
                CallState              = snap.CallState;
                MqttPublished          = snap.MqttPublished;
                MqttReceived           = snap.MqttReceived;
                MqttConnectionChanges  = snap.MqttConnectionChanges;
                SipInviteIn            = snap.SipInviteIn;
                SipInviteOut           = snap.SipInviteOut;
                SipInviteRejectedBusy  = snap.SipInviteRejectedBusy;
                CallsStarted           = snap.CallsStarted;
                CallsEnded             = snap.CallsEnded;
                DtmfSent               = snap.DtmfSent;
                DtmfReceived           = snap.DtmfReceived;
                AudioDeviceLost        = snap.AudioDeviceLost;
                Errors                 = snap.Errors;
                UptimeSeconds          = snap.UptimeSeconds;
                LastCallDurationSeconds = snap.LastCallDurationSeconds;
            });
        }

        public void Dispose() => _timer.Stop();
    }
}
