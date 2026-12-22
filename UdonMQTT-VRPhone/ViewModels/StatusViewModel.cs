using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using VRPhoneController;
using VRPhoneGUI.Services;
using Clipboard = System.Windows.Clipboard;

namespace VRPhoneGUI.ViewModels
{
    public class StatusViewModel : ViewModelBase, IDisposable
    {
        private const int MaxLogLines = 500;
        // The voice stream of a call is silent for longer than this only when it does not arrive.
        private const long NoVoiceMs = 3000;

        private readonly Func<bool> _isRunning;
        private readonly AudioMeters _meters = new();
        private readonly DispatcherTimer _timer;        // numbers and states
        private readonly DispatcherTimer _callTimer;    // running call and level meters
        private readonly DispatcherTimer _logTimer;

        /// <summary>Set by the window: nobody reads the meters while it is minimized.</summary>
        public bool WindowVisible { get; set; } = true;

        // ── States ────────────────────────────────────────────────────────────
        private bool _mqttConnected;
        public bool MqttConnected { get => _mqttConnected; private set => SetField(ref _mqttConnected, value); }

        private bool _sipRegistered;
        public bool SipRegistered { get => _sipRegistered; private set => SetField(ref _sipRegistered, value); }

        private bool _phoneConnected;
        public bool PhoneConnected { get => _phoneConnected; private set => SetField(ref _phoneConnected, value); }

        private bool _playbackOk;
        public bool PlaybackOk { get => _playbackOk; private set => SetField(ref _playbackOk, value); }

        private bool _recordingOk;
        public bool RecordingOk { get => _recordingOk; private set => SetField(ref _recordingOk, value); }

        private bool _phonebookRunning;
        public bool PhonebookRunning { get => _phonebookRunning; private set => SetField(ref _phonebookRunning, value); }

        private bool _callActive;
        public bool CallActive { get => _callActive; private set => SetField(ref _callActive, value); }

        private bool _noVoice;
        public bool NoVoice { get => _noVoice; private set => SetField(ref _noVoice, value); }

        private string _sipText = "";
        public string SipText { get => _sipText; private set => SetField(ref _sipText, value); }

        private string _phoneText = "";
        public string PhoneText { get => _phoneText; private set => SetField(ref _phoneText, value); }

        private string _playbackText = "";
        public string PlaybackText { get => _playbackText; private set => SetField(ref _playbackText, value); }

        private string _recordingText = "";
        public string RecordingText { get => _recordingText; private set => SetField(ref _recordingText, value); }

        private string _phonebookText = "";
        public string PhonebookText { get => _phonebookText; private set => SetField(ref _phonebookText, value); }

        private string _callText = "";
        public string CallText { get => _callText; private set => SetField(ref _callText, value); }

        private string _callTime = "";
        public string CallTime { get => _callTime; private set => SetField(ref _callTime, value); }

        private string _voiceText = "";
        public string VoiceText { get => _voiceText; private set => SetField(ref _voiceText, value); }

        // ── Numbers ───────────────────────────────────────────────────────────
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

        private long _sipRegisterFailed;
        public long SipRegisterFailed { get => _sipRegisterFailed; private set => SetField(ref _sipRegisterFailed, value); }

        private long _callsAnswered;
        public long CallsAnswered { get => _callsAnswered; private set => SetField(ref _callsAnswered, value); }

        private long _callsMissed;
        public long CallsMissed { get => _callsMissed; private set => SetField(ref _callsMissed, value); }

        private long _callsNotAnswered;
        public long CallsNotAnswered { get => _callsNotAnswered; private set => SetField(ref _callsNotAnswered, value); }

        private long _callsRejected;
        public long CallsRejected { get => _callsRejected; private set => SetField(ref _callsRejected, value); }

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

        private double _playbackLevel;
        public double PlaybackLevel { get => _playbackLevel; private set => SetField(ref _playbackLevel, value); }

        private double _recordingLevel;
        public double RecordingLevel { get => _recordingLevel; private set => SetField(ref _recordingLevel, value); }

        // ── Recent calls ──────────────────────────────────────────────────────
        public ObservableCollection<CallLogEntry> RecentCalls { get; } = new();

        private bool _hasRecentCalls;
        public bool HasRecentCalls { get => _hasRecentCalls; private set => SetField(ref _hasRecentCalls, value); }

        private int _callHistoryVersion = -1;

        // ── Log ───────────────────────────────────────────────────────────────
        // Lines wait in a bounded queue and reach the list in batches: a SIP log storm (thousands
        // of lines per second) must not flood the UI thread.
        private readonly ConcurrentQueue<string> _pendingLog = new();
        public LogLineCollection LogLines { get; } = new();
        public ICollectionView LogLinesView { get; }

        private string _logFilter = "";
        public string LogFilter
        {
            get => _logFilter;
            set { if (SetField(ref _logFilter, value)) LogLinesView.Refresh(); }
        }

        private bool _autoScroll = true;
        public bool AutoScroll { get => _autoScroll; set => SetField(ref _autoScroll, value); }

        // ── Commands ──────────────────────────────────────────────────────────
        public RelayCommand ClearLogCommand { get; }
        public RelayCommand CopyLogCommand { get; }
        public RelayCommand OpenLogFolderCommand { get; }
        public RelayCommand RefreshNowCommand { get; }
        public RelayCommand SeatPhoneCommand { get; }

        public StatusViewModel(Func<bool> isRunning, Action seatPhone)
        {
            _isRunning = isRunning;

            LogLinesView = CollectionViewSource.GetDefaultView(LogLines);
            LogLinesView.Filter = o => _logFilter.Length == 0 || ((string)o).Contains(_logFilter, StringComparison.OrdinalIgnoreCase);

            ClearLogCommand      = new RelayCommand(() => LogLines.Clear());
            CopyLogCommand       = new RelayCommand(CopyLog);
            OpenLogFolderCommand = new RelayCommand(OpenLogFolder);
            RefreshNowCommand    = new RelayCommand(async () => await RefreshAsync());
            SeatPhoneCommand     = new RelayCommand(seatPhone, () => PhoneConnected);

            _timer     = StartTimer(2000, async () => await RefreshAsync());
            _callTimer = StartTimer(100, RefreshCall);
            _logTimer  = StartTimer(250, FlushLog);
            RefreshStates();
            RefreshCall();
        }

        private static DispatcherTimer StartTimer(int ms, Action tick)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => tick();
            timer.Start();
            return timer;
        }

        // ── Refresh ───────────────────────────────────────────────────────────
        private async Task RefreshAsync()
        {
            var snap = await MetricsService.ReadAsync();   // comes back to the UI thread
            RefreshStates(snap);
            RefreshRecentCalls();
            if (!snap.Available) return;

            MqttPublished           = snap.MqttPublished;
            MqttReceived            = snap.MqttReceived;
            MqttConnectionChanges   = snap.MqttConnectionChanges;
            SipInviteIn             = snap.SipInviteIn;
            SipInviteOut            = snap.SipInviteOut;
            SipRegisterFailed       = snap.SipRegisterFailed;
            CallsAnswered           = snap.CallsStarted;
            CallsMissed             = snap.CallsMissed;
            CallsNotAnswered        = snap.CallsNotAnswered;
            CallsRejected           = snap.CallsRejected;
            DtmfSent                = snap.DtmfSent;
            DtmfReceived            = snap.DtmfReceived;
            AudioDeviceLost         = snap.AudioDeviceLost;
            Errors                  = snap.Errors;
            UptimeSeconds           = snap.UptimeSeconds;
            LastCallDurationSeconds = snap.LastCallDurationSeconds;
        }

        private void RefreshStates(VRPhoneMetricsSnapshot? snap = null)
        {
            bool running = _isRunning();

            MqttConnected = running && snap?.MqttConnected == true;
            SipRegistered = running && snap?.SipRegistered == true;
            SipText       = running ? PhoneStatus.SipText : "Not registered";

            PhoneConnected = running && PhoneStatus.PhoneMatched && !PhoneStatus.PhoneWrongName;
            SeatPhoneCommand.RaiseCanExecuteChanged();
            PhoneText = !running || !PhoneStatus.PhoneMatched ? "Not found"
                : PhoneStatus.PhoneWrongName ? "Unreachable: Player Name must match exactly"
                : $"Connected, last heard {Ago(PhoneStatus.PhoneSeenUnixMs)}";

            (PlaybackOk, PlaybackText)   = Describe(running, PhoneStatus.Playback);
            (RecordingOk, RecordingText) = Describe(running, PhoneStatus.Recording);

            PhonebookRunning = running && PhoneStatus.PhonebookRunning;
            PhonebookText = !PhonebookRunning ? "Server not running"
                : PhoneStatus.PhonebookFetchedUnixMs == 0 ? "Not downloaded yet"
                : $"Downloaded {Ago(PhoneStatus.PhonebookFetchedUnixMs)}";
        }

        private static (bool Ok, string Text) Describe(bool running, PhoneStatus.AudioDevice device)
        {
            if (!running || device.Name.Length == 0) return (false, "Not in use");
            if (!device.Found) return (false, $"'{device.Configured}' not found, using the Windows default");
            if (!device.Available) return (false, $"{device.Name} is gone");
            return (true, device.Name);
        }

        private void RefreshCall()
        {
            bool running = _isRunning();
            var (state, active, text, time) = DescribeCall(running);
            var talk = running ? CallHistory.Current?.TalkTime ?? TimeSpan.Zero : TimeSpan.Zero;
            CallActive = active;
            CallText   = text;
            CallTime   = time;

            var (received, lost, sent, silentMs) = running ? RtpStats.Current : default;
            NoVoice = state == "incall" && talk.TotalMilliseconds > NoVoiceMs && (silentMs < 0 || silentMs > NoVoiceMs);
            VoiceText = !active || state is "incoming" ? ""
                : NoVoice ? $"No voice from the other side ({sent:N0} packets sent)"
                : $"{received:N0} packets received, {lost:N0} lost, {sent:N0} sent";

            if (running && WindowVisible) (PlaybackLevel, RecordingLevel) = _meters.Read();
            else PlaybackLevel = RecordingLevel = 0;
        }

        /// <summary>The call in words, also for the tray icon.</summary>
        internal static (string State, bool Active, string Text, string Time) DescribeCall(bool running)
        {
            string state = running ? PhoneStatus.CallState : "idle";
            var current = running ? CallHistory.Current : null;
            if (current is not { } c) return (state, false, "Not in a call", "");

            string who = string.IsNullOrWhiteSpace(c.Call.DisplayName) || c.Call.DisplayName == c.Call.Number
                ? c.Call.Number : $"{c.Call.DisplayName} ({c.Call.Number})";
            string text = state switch
            {
                "incoming"               => $"Incoming call from {who}",
                "dialing"                => $"Calling {who}",
                "ringing"                => $"Ringing at {who}",
                "transfer"               => $"Transferring {who}",
                "conference"             => $"Joining the conference with {who}",
                _ when c.Call.Outcome == CallOutcome.Answered => $"In a call with {who}",
                _                        => who,
            };
            string time = c.Call.Outcome == CallOutcome.Answered ? $"{(int)c.TalkTime.TotalMinutes:00}:{c.TalkTime.Seconds:00}" : "";
            return (state, true, text, time);
        }

        private static string Ago(long unixMs)
        {
            long s = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - unixMs) / 1000);
            return s < 120 ? $"{s} s ago" : s < 7200 ? $"{s / 60} min ago" : $"{s / 3600} h ago";
        }

        /// <summary>Rebuilds the call list only when CallHistory actually changed -
        /// this ticks every 2 s and a blind rebuild would fight the user's scroll.</summary>
        private void RefreshRecentCalls()
        {
            int version = CallHistory.Version;
            if (version == _callHistoryVersion) return;
            _callHistoryVersion = version;

            RecentCalls.Clear();
            foreach (var record in CallHistory.Snapshot())
                RecentCalls.Add(CallLogEntry.From(record));

            HasRecentCalls = RecentCalls.Count > 0;
        }

        // ── Log ───────────────────────────────────────────────────────────────
        /// <summary>Called by MainViewModel when the service emits a console line; any thread.</summary>
        public void AddLogLine(string line)
        {
            _pendingLog.Enqueue(line);
            while (_pendingLog.Count > MaxLogLines && _pendingLog.TryDequeue(out _)) { }
        }

        private void FlushLog()
        {
            if (_pendingLog.IsEmpty) return;
            var batch = new List<string>();
            while (batch.Count < MaxLogLines && _pendingLog.TryDequeue(out var line)) batch.Add(line);
            LogLines.AppendCapped(batch, MaxLogLines);
        }

        private void CopyLog()
        {
            try { Clipboard.SetText(string.Join(Environment.NewLine, LogLinesView.Cast<string>())); }
            catch { /* the clipboard can be locked by another process */ }
        }

        private void OpenLogFolder()
        {
            try { Process.Start(new ProcessStartInfo { FileName = ConfigService.DataDir, UseShellExecute = true }); }
            catch { /* non-fatal */ }
        }

        public void Dispose()
        {
            _timer.Stop();
            _callTimer.Stop();
            _logTimer.Stop();
            _meters.Dispose();
        }
    }

    /// <summary>One row of the Status tab's "Last calls" list. Pre-formatted so the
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

        internal static CallLogEntry From(CallRecord r) => new()
        {
            Time        = r.StartedLocal.ToString("HH:mm:ss"),
            Direction   = r.Outgoing ? "out" : "in",
            Number      = r.Number,
            DisplayName = string.IsNullOrWhiteSpace(r.DisplayName) ? null : r.DisplayName,
            Outcome     = Describe(r.Outcome),
            Duration    = FormatDuration(r),
        };

        private static string Describe(CallOutcome outcome) => outcome switch
        {
            CallOutcome.Ringing  => "ringing",
            CallOutcome.Answered => "answered",
            CallOutcome.Missed   => "missed",
            CallOutcome.NoAnswer => "no-answer",
            CallOutcome.Busy     => "busy",
            CallOutcome.NoPhone  => "no-phone",
            CallOutcome.Offline  => "offline",
            CallOutcome.Rejected => "rejected",
            _                                      => "unknown",
        };

        private static string FormatDuration(CallRecord r)
        {
            if (r.Outcome != CallOutcome.Answered) return "—";
            int total = (int)r.Duration.TotalSeconds;
            if (total <= 0) return "—";
            return total >= 60 ? $"{total / 60}m{total % 60:00}s" : $"{total}s";
        }
    }
}
