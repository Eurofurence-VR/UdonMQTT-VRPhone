using System.Net.Http;

namespace VRPhoneGUI.Services
{
    public class VRPhoneMetricsSnapshot
    {
        public bool Available { get; set; }
        // Status gauges
        public bool MqttConnected { get; set; }
        public bool SipRegistered { get; set; }
        public bool AudioDeviceAvailable { get; set; }
        public bool CallActive { get; set; }
        public string CallState { get; set; } = "unknown";
        // Counters
        public long MqttPublished { get; set; }
        public long MqttReceived { get; set; }
        public long MqttConnectionChanges { get; set; }
        public long SipInviteIn { get; set; }
        public long SipInviteOut { get; set; }
        public long SipInviteRejectedBusy { get; set; }
        public long CallsStarted { get; set; }
        public long CallsEnded { get; set; }
        public long DtmfSent { get; set; }
        public long DtmfReceived { get; set; }
        public long AudioDeviceLost { get; set; }
        public long Errors { get; set; }
        public double UptimeSeconds { get; set; }
        public double LastCallDurationSeconds { get; set; }
    }

    public class MetricsService
    {
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

        public async Task<VRPhoneMetricsSnapshot> FetchAsync(string host, int port)
        {
            try
            {
                string url = $"http://{host}:{port}/metrics";
                string text = await _http.GetStringAsync(url).ConfigureAwait(false);
                return Parse(text);
            }
            catch
            {
                return new VRPhoneMetricsSnapshot { Available = false };
            }
        }

        private static VRPhoneMetricsSnapshot Parse(string text)
        {
            var vals = new Dictionary<string, double>(StringComparer.Ordinal);
            string callState = "unknown";
            long dtmfSent = 0;
            long dtmfReceived = 0;

            foreach (var rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                int space = line.IndexOf(' ');
                if (space < 1) continue;

                string name = line[..space];
                string valStr = line[(space + 1)..].Trim();

                // vrphone_call_state{state="idle"} 1  — find the active state
                if (name.StartsWith("vrphone_call_state{state=\"") && name.EndsWith("\"}"))
                {
                    int start = "vrphone_call_state{state=\"".Length;
                    string stateName = name[start..^2];
                    if (double.TryParse(valStr, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double sv) && sv >= 1.0)
                    {
                        callState = stateName;
                    }
                    continue;
                }

                // Sum DTMF digit counters (labeled)
                if (name.StartsWith("vrphone_dtmf_sent_total{"))
                {
                    if (double.TryParse(valStr, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double dv))
                        dtmfSent += (long)dv;
                    continue;
                }
                if (name.StartsWith("vrphone_dtmf_received_total{"))
                {
                    if (double.TryParse(valStr, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double dv))
                        dtmfReceived += (long)dv;
                    continue;
                }

                // Skip remaining labeled metrics
                if (name.Contains('{')) continue;

                if (double.TryParse(valStr, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double v))
                {
                    vals[name] = v;
                }
            }

            return new VRPhoneMetricsSnapshot
            {
                Available = true,
                MqttConnected          = GetBool(vals, "vrphone_mqtt_connected"),
                SipRegistered          = GetBool(vals, "vrphone_sip_registered"),
                AudioDeviceAvailable   = GetBool(vals, "vrphone_audio_device_available"),
                CallActive             = GetBool(vals, "vrphone_call_active"),
                CallState              = callState,
                MqttPublished          = (long)GetVal(vals, "vrphone_mqtt_messages_published_total"),
                MqttReceived           = (long)GetVal(vals, "vrphone_mqtt_messages_received_total"),
                MqttConnectionChanges  = (long)GetVal(vals, "vrphone_mqtt_connection_changes_total"),
                SipInviteIn            = (long)GetVal(vals, "vrphone_sip_invite_in_total"),
                SipInviteOut           = (long)GetVal(vals, "vrphone_sip_invite_out_total"),
                SipInviteRejectedBusy  = (long)GetVal(vals, "vrphone_sip_invite_rejected_busy_total"),
                CallsStarted           = (long)GetVal(vals, "vrphone_calls_started_total"),
                CallsEnded             = (long)GetVal(vals, "vrphone_calls_ended_total"),
                DtmfSent               = dtmfSent,
                DtmfReceived           = dtmfReceived,
                AudioDeviceLost        = (long)GetVal(vals, "vrphone_audio_device_lost_total"),
                Errors                 = (long)GetVal(vals, "vrphone_errors_total"),
                UptimeSeconds          = GetVal(vals, "vrphone_process_uptime_seconds"),
                LastCallDurationSeconds = GetVal(vals, "vrphone_last_call_duration_seconds"),
            };
        }

        private static bool GetBool(Dictionary<string, double> d, string k)
            => d.TryGetValue(k, out double v) && v >= 1.0;

        private static double GetVal(Dictionary<string, double> d, string k)
            => d.TryGetValue(k, out double v) ? v : 0.0;
    }
}
