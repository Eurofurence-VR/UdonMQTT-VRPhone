using Prometheus;
using System.Reflection;

namespace VRPhoneController
{
    /// <summary>
    /// Prometheus metrics helper based on the prometheus-net library.
    /// VRPhone edition.
    /// </summary>
    class PrometheusMetricsNet
    {
        private static MetricServer server;
        private static readonly object serverLock = new object();
        private static bool serverStarted;

        // Static ctor: set up build info & before-collect callback
        static PrometheusMetricsNet()
        {
            try
            {
                var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                var version = asm.GetName().Version?.ToString() ?? "unknown";

                // Expose build info (best-effort)
                BuildInfo.WithLabels(version).Set(1);

                // Ensure uptime is updated right before metrics are collected
                Metrics.DefaultRegistry.AddBeforeCollectCallback(UpdateDynamicMetrics);
            }
            catch
            {
                // Never crash app due to metrics; swallow any reflection/registry issues.
            }
        }

        // Process lifetime tracking for uptime
        private static readonly DateTime _processStartTimeUtc = DateTime.UtcNow;

        // --- Metric definitions ---

        // Build info
        private static readonly Gauge BuildInfo = Metrics.CreateGauge(
            "vrphone_build_info",
            "VRPhone build info (value is always 1).",
            new GaugeConfiguration
            {
                LabelNames = new[] { "version" }
            });

        // MQTT counters / gauges
        private static readonly Counter MqttMessagesPublishedTotal = Metrics.CreateCounter(
            "vrphone_mqtt_messages_published_total",
            "Total number of MQTT messages published by VRPhone.");

        private static readonly Counter MqttMessagesReceivedTotal = Metrics.CreateCounter(
            "vrphone_mqtt_messages_received_total",
            "Total number of MQTT messages received by VRPhone.");

        private static readonly Counter MqttConnectionChangesTotal = Metrics.CreateCounter(
            "vrphone_mqtt_connection_changes_total",
            "Number of VRPhone MQTT connection state changes.");

        private static readonly Gauge MqttConnected = Metrics.CreateGauge(
            "vrphone_mqtt_connected",
            "Whether VRPhone is currently connected to the MQTT broker (1 = connected, 0 = disconnected).");

        private static readonly Counter ErrorsTotal = Metrics.CreateCounter(
            "vrphone_errors_total",
            "Total number of internal errors tracked by VRPhone.");

        // Simple process uptime gauge (updated on collection)
        private static readonly Gauge ProcessUptimeSeconds = Metrics.CreateGauge(
            "vrphone_process_uptime_seconds",
            "Uptime of the VRPhone process in seconds.");

        // --- SIP / call metrics ---

        private static readonly Counter SipRegisterSuccessTotal = Metrics.CreateCounter(
            "vrphone_sip_register_success_total",
            "Total number of successful SIP registrations.");

        private static readonly Counter SipRegisterFailedTotal = Metrics.CreateCounter(
            "vrphone_sip_register_failed_total",
            "Total number of failed SIP registrations.");

        private static readonly Gauge SipRegistered = Metrics.CreateGauge(
            "vrphone_sip_registered",
            "Whether VRPhone is currently registered with the SIP server (1 = registered, 0 = not registered).");

        private static readonly Counter SipInviteInTotal = Metrics.CreateCounter(
            "vrphone_sip_invite_in_total",
            "Total number of inbound SIP INVITE requests received.");

        private static readonly Counter SipInviteOutTotal = Metrics.CreateCounter(
            "vrphone_sip_invite_out_total",
            "Total number of outbound SIP INVITE requests sent.");

        private static readonly Counter SipInviteRejectedBusyTotal = Metrics.CreateCounter(
            "vrphone_sip_invite_rejected_busy_total",
            "Total number of inbound INVITEs rejected with busy (486).");

        private static readonly Counter SipInviteRejectedNoPhoneTotal = Metrics.CreateCounter(
            "vrphone_sip_invite_rejected_no_phone_total",
            "Total number of inbound INVITEs rejected with temporarily unavailable (480) because no ingame phone is matched.");

        private static readonly Counter CallsStartedTotal = Metrics.CreateCounter(
            "vrphone_calls_started_total",
            "Total number of calls that entered incall state.");

        private static readonly Counter CallsEndedTotal = Metrics.CreateCounter(
            "vrphone_calls_ended_total",
            "Total number of calls that ended.");

        private static readonly Gauge CallActive = Metrics.CreateGauge(
            "vrphone_call_active",
            "Whether a call is currently active (1 = yes, 0 = no).");

        private static readonly Gauge CallState = Metrics.CreateGauge(
            "vrphone_call_state",
            "Current VRPhone call state (1 for the current state, 0 for others).",
            new GaugeConfiguration { LabelNames = new[] { "state" } });

        private static readonly Gauge LastCallDurationSeconds = Metrics.CreateGauge(
            "vrphone_last_call_duration_seconds",
            "Duration of the most recently ended call in seconds.");

        // DTMF metrics
        private static readonly Counter DtmfReceivedTotal = Metrics.CreateCounter(
            "vrphone_dtmf_received_total",
            "Total number of DTMF digits received.",
            new CounterConfiguration { LabelNames = new[] { "digit" } });

        private static readonly Counter DtmfSentTotal = Metrics.CreateCounter(
            "vrphone_dtmf_sent_total",
            "Total number of DTMF digits sent.",
            new CounterConfiguration { LabelNames = new[] { "digit" } });

        // Audio device metrics
        private static readonly Counter AudioDeviceLostTotal = Metrics.CreateCounter(
            "vrphone_audio_device_lost_total",
            "Total number of times the configured audio device was lost.");

        private static readonly Counter AudioDeviceRestoredTotal = Metrics.CreateCounter(
            "vrphone_audio_device_restored_total",
            "Total number of times the configured audio device was restored.");

        private static readonly Gauge AudioDeviceAvailable = Metrics.CreateGauge(
            "vrphone_audio_device_available",
            "Whether the configured audio device is currently available (1 = yes, 0 = no).");

        // Track call start time to calculate duration on end
        private static DateTime? _currentCallStartUtc = null;

        /// <summary>
        /// Starts the prometheus-net MetricServer.
        /// Call this once during startup (idempotent).
        /// </summary>
        public static void StartServer(Config config)
        {
            lock (serverLock)
            {
                if (serverStarted)
                    return;

                try
                {
                    server = new MetricServer(hostname: config.PrometheusMetricsHost, port: config.PrometheusMetricsPort);
                    server.Start();
                    serverStarted = true;

                    Console.WriteLine($"Prometheus metrics listening on http://{config.PrometheusMetricsHost}:{config.PrometheusMetricsPort}/metrics");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Failed to start Prometheus metrics server: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Stops the prometheus-net MetricServer (optional).
        /// Safe to call even if never started.
        /// </summary>
        public static void StopServer()
        {
            lock (serverLock)
            {
                if (!serverStarted)
                    return;

                try
                {
                    server?.Stop();
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    server = null;
                    serverStarted = false;
                }
            }
        }

        #region Public metric update helpers

        // MQTT
        public static void IncrementMqttMessagesPublished() => MqttMessagesPublishedTotal.Inc();
        public static void IncrementMqttMessagesReceived() => MqttMessagesReceivedTotal.Inc();
        public static void IncrementMqttConnectionChange() => MqttConnectionChangesTotal.Inc();
        public static void SetMqttConnected(bool connected) => MqttConnected.Set(connected ? 1 : 0);
        public static void IncrementError() => ErrorsTotal.Inc();

        // SIP registration
        public static void IncrementSipRegisterSuccess() => SipRegisterSuccessTotal.Inc();
        public static void IncrementSipRegisterFailed() => SipRegisterFailedTotal.Inc();
        public static void SetSipRegistered(bool registered) => SipRegistered.Set(registered ? 1 : 0);

        // INVITE direction
        public static void IncrementSipInviteIn() => SipInviteInTotal.Inc();
        public static void IncrementSipInviteOut() => SipInviteOutTotal.Inc();

        public static void IncrementSipInviteRejectedBusy() => SipInviteRejectedBusyTotal.Inc();

        public static void IncrementSipInviteRejectedNoPhone() => SipInviteRejectedNoPhoneTotal.Inc();

        // Call state machine
        public static void SetCallActive(bool active)
        {
            CallActive.Set(active ? 1 : 0);

            if (!active)
                _currentCallStartUtc = null;
        }

        /// <summary>
        /// Set the current call state; this will set the selected state's gauge to 1 and reset others to 0.
        /// Call this whenever your VRPhone publishes a new state (dialing/incoming/ringing/incall/busy/ended/idle/dtmf).
        /// </summary>
        public static void SetCallState(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
                state = "unknown";

            state = state.Trim().ToLowerInvariant();

            // Reset known states to 0 then set current to 1.
            // Keep this list in sync with your VRChat switch cases.
            string[] known =
            {
                "idle", "dialing", "incoming", "ringing", "incall", "busy", "ended", "dtmf", "unknown"
            };

            foreach (var s in known)
                CallState.WithLabels(s).Set(s == state ? 1 : 0);

            // Track call start/stop boundaries
            if (state == "incall")
            {
                if (_currentCallStartUtc == null)
                {
                    _currentCallStartUtc = DateTime.UtcNow;
                    CallsStartedTotal.Inc();
                }

                SetCallActive(true);
            }
            else if (state == "ended" || state == "idle")
            {
                if (_currentCallStartUtc != null)
                {
                    var dur = (DateTime.UtcNow - _currentCallStartUtc.Value).TotalSeconds;
                    LastCallDurationSeconds.Set(dur);
                    _currentCallStartUtc = null;
                }

                if (state == "ended")
                    CallsEndedTotal.Inc();

                SetCallActive(false);
            }
        }

        // DTMF
        public static void IncrementDtmfReceived(string digit)
        {
            digit = string.IsNullOrWhiteSpace(digit) ? "?" : digit.Trim();
            DtmfReceivedTotal.WithLabels(digit).Inc();
        }

        public static void IncrementDtmfSent(string digit)
        {
            digit = string.IsNullOrWhiteSpace(digit) ? "?" : digit.Trim();
            DtmfSentTotal.WithLabels(digit).Inc();
        }

        // Audio device
        public static void IncrementAudioDeviceLost() => AudioDeviceLostTotal.Inc();
        public static void IncrementAudioDeviceRestored() => AudioDeviceRestoredTotal.Inc();
        public static void SetAudioDeviceAvailable(bool available) => AudioDeviceAvailable.Set(available ? 1 : 0);

        #endregion

        #region Internal dynamic metrics

        private static void UpdateDynamicMetrics()
        {
            try
            {
                var uptimeSeconds = (DateTime.UtcNow - _processStartTimeUtc).TotalSeconds;
                ProcessUptimeSeconds.Set(uptimeSeconds);
            }
            catch
            {
                // Never throw in before-collect callbacks.
            }
        }

        #endregion
    }
}