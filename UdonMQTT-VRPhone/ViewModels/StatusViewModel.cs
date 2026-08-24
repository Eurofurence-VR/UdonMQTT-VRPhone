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

        // ── Recent calls ──────────────────────────────────────────────────────
        public ObservableCollection<CallLogEntry> RecentCalls { get; } = new();

        private bool _hasRecentCalls;
        public bool HasRecentCalls { get => _hasRecentCalls; private set => SetField(ref _hasRecentCalls, value); }

        private int _callHistoryVersion = -1;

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
        // Log lines are batched through a bounded buffer with at most ONE queued dispatcher
        // operation: one InvokeAsync per line let a SIP log storm (thousands of lines/s) grow
        // the dispatcher queue without bound — that was the "memory leak" and the frozen UI.
        private readonly object _logBufferSync = new();
        private readonly List<string> _logBuffer = new();
        private bool _logFlushQueued;

        public void AddLogLine(string line)
        {
            lock (_logBufferSync)
            {
                _logBuffer.Add(line);
                if (_logBuffer.Count > MaxLogLines)
                    _logBuffer.RemoveRange(0, _logBuffer.Count - MaxLogLines);
                if (_logFlushQueued)
                    return;
                _logFlushQueued = true;
            }
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                List<string> batch;
                lock (_logBufferSync)
                {
                    batch = new List<string>(_logBuffer);
                    _logBuffer.Clear();
                    _logFlushQueued = false;
                }
                foreach (var l in batch)
                    LogLines.Add(l);
                while (LogLines.Count > MaxLogLines)
                    LogLines.RemoveAt(0);
            }, DispatcherPriority.Background);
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
                // Read in-process, so the call list stays live even when the metrics
                // endpoint is unavailable (port conflict) and the rest goes blank.
                RefreshRecentCalls();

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

        /// <summary>Rebuilds the call list only when CallHistory actually changed —
        /// this ticks every 2 s and a blind rebuild would fight the user's scroll.</summary>
        private void RefreshRecentCalls()
        {
            int version = VRPhoneController.CallHistory.Version;
            if (version == _callHistoryVersion) return;
            _callHistoryVersion = version;

            RecentCalls.Clear();
            foreach (var record in VRPhoneController.CallHistory.Snapshot())
                RecentCalls.Add(CallLogEntry.From(record));

            HasRecentCalls = RecentCalls.Count > 0;
        }

        public void Dispose() => _timer.Stop();
    }

    /// <summary>One row of the Status tab's "LAST CALLS" list. Pre-formatted so the
    /// DataTemplate stays declarative, same as the bridge's subscription rows.</summary>
    public class CallLogEntry
    {
        public string Time { get; init; } = "";
        public string Direction { get; init; } = "";
        public string Number { get; init; } = "";
        public string Outcome { get; init; } = "";
        public string Duration { get; init; } = "";
        /// <summary>Shown as the row tooltip when the PBX sent a display name.</summary>
        public string? DisplayName { get; init; }

        internal static CallLogEntry From(VRPhoneController.CallRecord r) => new()
        {
            Time        = r.StartedLocal.ToString("HH:mm:ss"),
            Direction   = r.Outgoing ? "out" : "in",
            Number      = r.Number,
            DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? null : r.DisplayName,
            Outcome     = Describe(r.Outcome),
            Duration    = FormatDuration(r),
        };

        private static string Describe(VRPhoneController.CallOutcome outcome) => outcome switch
        {
            VRPhoneController.CallOutcome.Ringing  => "ringing",
            VRPhoneController.CallOutcome.Answered => "answered",
            VRPhoneController.CallOutcome.Missed   => "missed",
            VRPhoneController.CallOutcome.NoAnswer => "no-answer",
            VRPhoneController.CallOutcome.Busy     => "busy",
            VRPhoneController.CallOutcome.NoPhone  => "no-phone",
            VRPhoneController.CallOutcome.Offline  => "offline",
            VRPhoneController.CallOutcome.Rejected => "rejected",
            _                                      => "unknown",
        };

        private static string FormatDuration(VRPhoneController.CallRecord r)
        {
            if (r.Outcome != VRPhoneController.CallOutcome.Answered) return "—";
            int total = (int)r.Duration.TotalSeconds;
            if (total <= 0) return "—";
            return total >= 60 ? $"{total / 60}m{total % 60:00}s" : $"{total}s";
        }
    }
}
