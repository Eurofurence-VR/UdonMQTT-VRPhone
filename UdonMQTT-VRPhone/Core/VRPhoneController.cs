using MQTTnet;
using SIPSorcery.Media;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Windows;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace VRPhoneController
{
    class VRPhoneManager
    {
        private readonly IMqttClient mqttClient;
        private readonly MqttClientOptions mqttOptions;

        private readonly string stateTopic;
        private readonly string commandTopic;
        private readonly string ackTopic;
        private readonly string errorTopic;
        private readonly string dtmfTopic;
        private readonly string discoveryTopic;
        private readonly string logsTopic;

        private volatile bool debugMode;
        private readonly Config config;

        private static readonly JsonSerializerOptions JsonNoNullOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // ---- SIP (SIPSorcery)
        private readonly SIPTransport sipTransport;
        private readonly SIPUserAgent userAgent;
        private readonly SIPRegistrationUserAgent? regUserAgent;

        private readonly object sipLock = new object();
        private SIPServerUserAgent? pendingIncomingUas;
        private VoIPMediaSession? activeMediaSession;
        private WindowsAudioEndPoint? activeAudioEndPoint;
        private readonly AudioEncoder audioEncoder = new AudioEncoder();
        private DateTime _lastRingingUtc = DateTime.MinValue;
        // Atomic timestamp dedupe for non-attempt-id cases (incoming/unknown).
        private long _lastEndedTicks = 0;

        private string? activeCallNumber;
        private readonly DTMFGenerator dtmfGenerator;
        private readonly SoundPlayer soundPlayer;

        private volatile string? _currentLoop; // "dial", "ringing", "incoming" (optional)
        private volatile bool _earlyMediaActive = false;
        private readonly object _dtmfLocalLock = new object();
        private volatile bool _suppressRingback = false;
        private volatile bool _outgoingAnswered = false;
        private readonly object _callTaskLock = new object();
        private CancellationTokenSource? _activeCallCts;
        private Task? _activeCallTask;
        private volatile bool _cancelRequested = false;
        private volatile bool _outgoingAttemptInFlight = false;
        private volatile bool _conferencePending = false;
        private volatile bool _conferenceReconnecting = false;
        private string? _conferenceRoomNumber;
        private int _activeOutgoingAttemptId = 0;   // id of the current outgoing attempt
        private int _endedOutgoingAttemptId = 0;    // id that already emitted "ended"
        private volatile bool _activeCallIsOutgoing = false;
        private string? _lastKnownCallNumber;
        private string? _activeDiscoveredUuid; // UUID of the currently matched discovered phone
        private static readonly TimeSpan _discoveryTimeout = TimeSpan.FromSeconds(120);
        private System.Threading.Timer? _discoveryWatchdog;
        private readonly object _discoveryLock = new object();

        // ---- Anti-spam / timeout
        private readonly TimeSpan _outgoingCallTimeout = TimeSpan.FromSeconds(25); // "no answer" timeout
        private readonly TimeSpan _outgoingCooldown = TimeSpan.FromSeconds(3);     // block new call attempts for X sec
        private readonly TimeSpan _minHangupDelay = TimeSpan.FromSeconds(3); // Don't allow hangup for the first few seconds of a call

        private readonly TimeSpan _minCancelDelay = TimeSpan.FromMilliseconds(500);
        private readonly TimeSpan _cancelCooldown = TimeSpan.FromSeconds(1);

        private DateTime _nextAllowedOutgoingUtc = DateTime.MinValue;
        private DateTime _hangupBlockedUntilUtc = DateTime.MinValue;

        private DateTime _cancelBlockedUntilUtc = DateTime.MinValue;

        private CancellationTokenSource? _callTimeoutCts;
        private int _callAttemptId = 0;

        private readonly TimeSpan _hangupCommandDebounce = TimeSpan.FromMilliseconds(250);
        private DateTime _lastHangupCmdUtc = DateTime.MinValue;

        private CancellationTokenSource? _idleDelayCts;
        private volatile bool _intentionalDisconnect;

        // ---- Status state
        public ConcurrentDictionary<string, VRPhoneState> Calls { get; } =
            new ConcurrentDictionary<string, VRPhoneState>();

        // ---- Discovery state
        public ConcurrentDictionary<string, DiscoveredPhone> DiscoveredPhones { get; } =
            new ConcurrentDictionary<string, DiscoveredPhone>(StringComparer.OrdinalIgnoreCase);

        public event Action<VRPhoneEvent>? OnStatusEvent;
        public event Action<VRPhoneState>? OnCallUpdated;
        public event Action<DiscoveredPhone, bool>? OnPhoneDiscovered;

        private volatile bool _mqttOnline = false;

        // SIP registration lifecycle (deferred while no phone is matched when RequireDiscoveredPhone is set)
        private readonly object _regLock = new object();
        private bool _sipRegStarted = false;
        private readonly object _sipOfflineLock = new object();

        // ---- Command events
        public event Action<string>? OnCommandAck;
        public event Action<string, string>? OnCommandError;

        private AudioDeviceMonitor? _audioMonitor;
        private volatile bool _audioDeviceLost = false;

        // Resolved WaveOut/WaveIn device indices (from config device names)
        private readonly int _resolvedPlaybackIndex;
        private readonly int _resolvedRecordingIndex;

        public VRPhoneManager(Config config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            debugMode = config.DebugMode;
            this.config = config;

            // Resolve device names to WaveOut/WaveIn indices
            _resolvedPlaybackIndex = AudioDeviceHelper.ResolvePlaybackIndex(config.AudioPlaybackDevice);
            _resolvedRecordingIndex = AudioDeviceHelper.ResolveRecordingIndex(config.AudioRecordingDevice);

            if (debugMode)
            {
                AudioDeviceHelper.DumpAudioDevices();

                Console.WriteLine($"Configured Playback Device : '{config.AudioPlaybackDevice}' -> index {_resolvedPlaybackIndex} ({AudioDeviceHelper.GetPlaybackName(_resolvedPlaybackIndex)})");
                Console.WriteLine($"Configured Recording Device: '{config.AudioRecordingDevice}' -> index {_resolvedRecordingIndex} ({AudioDeviceHelper.GetRecordingName(_resolvedRecordingIndex)})");
            }

            // ---- DTMF Audio Setup
            dtmfGenerator = new DTMFGenerator(_resolvedPlaybackIndex);

            // ---- Audio Playback Setup
            soundPlayer = new SoundPlayer(_resolvedPlaybackIndex);

            // ---- Topics
            // Built once from md5(PlayerName) — the same hash the ingame prop computes from the
            // local display name — so the helper is reachable before any discovery round-trip.
            // Discovery is presence-only; a mismatch between announced and computed topics means
            // PlayerName does not exactly match the ingame name (md5 is case-sensitive).
            var baseTopic = string.IsNullOrWhiteSpace(config.IngameBaseTopic) ? "udonmqtt/vrphone" : config.IngameBaseTopic.TrimEnd('/');
            var playerHash = Md5Hex(config.PlayerName ?? "");
            commandTopic = $"{baseTopic}/command/{playerHash}";
            stateTopic = $"{baseTopic}/state/{playerHash}";
            ackTopic = $"{baseTopic}/ack/{playerHash}";
            errorTopic = $"{baseTopic}/error/{playerHash}";
            dtmfTopic = $"{baseTopic}/dtmf/{playerHash}";
            discoveryTopic = $"{baseTopic}/discovery/#";
            logsTopic = $"{baseTopic}/logs";

            // ---- MQTT
            var factory = new MqttClientFactory();
            mqttClient = factory.CreateMqttClient();

            var optionsBuilder = new MqttClientOptionsBuilder()
                .WithClientId("VRPhoneController_" + Guid.NewGuid().ToString("N"))
                .WithTcpServer(config.BrokerAddress, config.Port)
                .WithCredentials(config.Username, config.Password)
                .WithCleanSession();

            if (config.UseTLS)
            {
                optionsBuilder = optionsBuilder.WithTlsOptions(tls =>
                {
                    tls.UseTls(true);

                    if (config.AllowUntrustedCert)
                        tls.WithAllowUntrustedCertificates(true);

                    if (config.IgnoreCertErrors)
                    {
                        tls.WithIgnoreCertificateChainErrors(true);
                        tls.WithIgnoreCertificateRevocationErrors(true);
                    }
                });
            }

            mqttOptions = optionsBuilder.Build();

            mqttClient.ConnectedAsync += async e =>
            {
                Console.WriteLine("Connected to MQTT broker.");
                PrometheusMetricsNet.IncrementMqttConnectionChange();
                PrometheusMetricsNet.SetMqttConnected(true);

                _mqttOnline = true;

                await Task.CompletedTask;
            };

            mqttClient.DisconnectedAsync += async e =>
            {
                if (_intentionalDisconnect) return;

                Console.WriteLine("Disconnected from MQTT broker. Retrying...");
                PrometheusMetricsNet.IncrementMqttConnectionChange();
                PrometheusMetricsNet.SetMqttConnected(false);

                _mqttOnline = false;
                ForceSipOffline("MQTT disconnected");

                int delayMs = 1000;
                const int maxDelayMs = 30_000;

                while (!mqttClient.IsConnected && !_intentionalDisconnect)
                {
                    await Task.Delay(delayMs);

                    // Re-check after the backoff sleep: a DisconnectAsync (service
                    // restart/shutdown) during the delay must abort the reconnect, or
                    // this client would come back to life and resubscribe alongside the
                    // freshly built manager — two live sessions, every command twice.
                    if (_intentionalDisconnect) break;

                    Console.WriteLine($"MQTT reconnect attempt (backoff {delayMs}ms)...");
                    await TryConnect();

                    // If a disconnect was requested while TryConnect ran, undo it and stop
                    // before resubscribing — never leave an intentionally-dead client subscribed.
                    if (_intentionalDisconnect)
                    {
                        if (mqttClient.IsConnected)
                        {
                            try { await mqttClient.DisconnectAsync(); } catch { /* ignore */ }
                        }
                        break;
                    }

                    if (mqttClient.IsConnected)
                    {
                        Console.WriteLine("Reconnected to MQTT broker.");
                        await SubscribeAll();
                        break;
                    }

                    delayMs = Math.Min(delayMs * 2, maxDelayMs);
                }
            };

            mqttClient.ApplicationMessageReceivedAsync += async e =>
            {
                var topic = e.ApplicationMessage.Topic;

                var sequence = e.ApplicationMessage.Payload;
                var payload = sequence.IsSingleSegment ? sequence.FirstSpan.ToArray() : sequence.ToArray();

                PrometheusMetricsNet.IncrementMqttMessagesReceived();

                if (string.Equals(topic, commandTopic, StringComparison.OrdinalIgnoreCase))
                {
                    await HandleCommandMessage(topic, payload);
                }
                else if (IsDiscoveryTopic(topic))
                {
                    HandleDiscoveryMessage(topic, payload);
                }
            };
            // ---- Audio Encoder
            audioEncoder.SupportedFormats.Clear();
            audioEncoder.SupportedFormats.Add(
                new AudioFormat
                {
                    Codec = AudioCodecsEnum.PCMU,
                    FormatID = 0,
                    FormatName = "PCMU",
                    RtpClockRate = 8000,
                    ClockRate = 8000,
                    ChannelCount = 1
                });
            audioEncoder.SupportedFormats.Add(
                new AudioFormat
                {
                    Codec = AudioCodecsEnum.PCMA,
                    FormatID = 8,
                    FormatName = "PCMA",
                    RtpClockRate = 8000,
                    ClockRate = 8000,
                    ChannelCount = 1
                });
            audioEncoder.SupportedFormats.Add(
                new AudioFormat
                {
                    Codec = AudioCodecsEnum.G722,
                    FormatID = 9,
                    FormatName = "G722",
                    RtpClockRate = 8000,
                    ClockRate = 16000,
                    ChannelCount = 1
                });

            // ---- SIP
            sipTransport = new SIPTransport();

            sipTransport.SIPRequestInTraceEvent += (localEP, remoteEP, req) =>
            {
                if (debugMode) Console.WriteLine($"<-- {remoteEP} {req.Method} {req.URI}");
            };

            sipTransport.SIPRequestOutTraceEvent += (localEP, remoteEP, req) =>
            {
                if (debugMode && req.Method == SIPMethodsEnum.INVITE && req.Body != null)
                {
                    Console.WriteLine("=== INVITE SDP ===");
                    Console.WriteLine(req.Body);
                }
            };

            sipTransport.SIPResponseInTraceEvent += (localEP, remoteEP, resp) =>
            {
                if (debugMode && resp.Status == SIPResponseStatusCodesEnum.Ok && resp.Body != null)
                {
                    Console.WriteLine("=== 200 OK SDP ===");
                    Console.WriteLine(resp.Body);
                }
            };

            sipTransport.SIPResponseOutTraceEvent += (localEP, remoteEP, resp) =>
            {
                if (debugMode) Console.WriteLine($"--> {remoteEP} {(int)resp.Status} {resp.ReasonPhrase}");
            };

            sipTransport.SIPTransportRequestReceived += async (localEP, remoteEP, req) =>
            {
                try
                {
                    if (debugMode) Console.WriteLine($"<-- {remoteEP} {req.Method} {req.URI}");

                    // RFC 3261 §17: ACK never gets a response. An unmatched ACK (e.g. for our own
                    // tag-less 405) has no To-tag, slips past the inDialog gate below and used to
                    // hit the 405 catch-all — Asterisk then ACKs that 405 and the two sides
                    // ping-pong at line rate (4.2M messages in 34h on 2026-08-21, drowning the
                    // process until only static was left of the audio).
                    if (req.Method == SIPMethodsEnum.ACK)
                    {
                        return;
                    }

                    // Always handle SIP MESSAGE (PBX text/notifications)
                    if (req.Method == SIPMethodsEnum.MESSAGE)
                    {
                        var ok = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.Ok, null);
                        await sipTransport.SendResponseAsync(ok);

                        var fromUser = req?.Header?.From?.FromURI?.User;
                        var fromName = req?.Header?.From?.FromName;
                        var from = !string.IsNullOrWhiteSpace(fromName) ? fromName : fromUser;

                        EmitEvent(new VRPhoneEvent
                        {
                            EventName = "sipmsg",
                            Number = "_",
                            DisplayName = from,
                            Message = req?.Body
                        });

                        return;
                    }

                    // Always answer OPTIONS (PBX qualify/keepalive) BEFORE the in-dialog check.
                    // Asterisk can send OPTIONS with both From/To tags for in-dialog keep-alive;
                    // if we gate this behind inDialog, those get silently dropped → 405 from SipSorcery internals.
                    if (req.Method == SIPMethodsEnum.OPTIONS)
                    {
                        var ok = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.Ok, null);
                        ok.Header.Allow = "INVITE, ACK, CANCEL, BYE, OPTIONS, INFO, REFER, NOTIFY, MESSAGE";
                        await sipTransport.SendResponseAsync(ok);
                        return;
                    }

                    // In-dialog requests (ACK/BYE/CANCEL/etc.) should be handled by the transaction/dialog layer.
                    bool inDialog =
                        req.Header?.From?.FromTag != null &&
                        req.Header?.To?.ToTag != null;

                    if (inDialog)
                    {
                        // The user agent takes the requests of the running call. Nobody else answers
                        // the rest, and the PBX would repeat it for 32 seconds.
                        bool ours = userAgent.Dialogue?.CallId == req.Header.CallId;
                        if (ours && req.Method is (SIPMethodsEnum.BYE or SIPMethodsEnum.INVITE or SIPMethodsEnum.REFER or SIPMethodsEnum.NOTIFY))
                            return;

                        await sipTransport.SendResponseAsync(SIPResponse.GetResponse(req,
                            ours ? SIPResponseStatusCodesEnum.NotImplemented : SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist, null));
                        return;
                    }

                    if (req.Method == SIPMethodsEnum.REGISTER)
                    {
                        var ok = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.Ok, null);
                        await sipTransport.SendResponseAsync(ok);
                        return;
                    }

                    if (req.Method == SIPMethodsEnum.INVITE)
                    {
                        PrometheusMetricsNet.IncrementSipInviteIn();

                        // Hoisted above the reject paths below so each of them can log who
                        // it turned away — a caller that never rings is still a caller.
                        var fromUser = req?.Header?.From?.FromURI?.User;

                        // If MQTT is offline: reject INVITE (but keep OPTIONS alive!)
                        if (!_mqttOnline)
                        {
                            var resp = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.ServiceUnavailable, null);
                            await sipTransport.SendResponseAsync(resp);
                            CallHistory.AddRejected(fromUser, CallOutcome.Offline);
                            return;
                        }

                        // No ingame phone matched yet: nobody could see or answer the call,
                        // so tell the PBX we're not here instead of ringing into the void.
                        if (config.RequireDiscoveredPhone && !HasMatchedPhone)
                        {
                            if (debugMode) Console.WriteLine("[INCOMING] Rejecting INVITE (480): no ingame phone matched.");
                            var resp = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.TemporarilyUnavailable, null);
                            await sipTransport.SendResponseAsync(resp);
                            PrometheusMetricsNet.IncrementSipInviteRejectedNoPhone();
                            CallHistory.AddRejected(fromUser, CallOutcome.NoPhone);
                            return;
                        }

                        bool busy = IsCallSessionActive || userAgent.IsCalling || pendingIncomingUas != null;
                        if (busy)
                        {
                            var resp = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.BusyHere, null);
                            await sipTransport.SendResponseAsync(resp);
                            PrometheusMetricsNet.IncrementSipInviteRejectedBusy();
                            CallHistory.AddRejected(fromUser, CallOutcome.Busy);
                            return;
                        }

                        if (IsSelfUser(fromUser))
                        {
                            // Reject self-call
                            var resp = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.BusyHere, null);
                            await sipTransport.SendResponseAsync(resp);
                            CallHistory.AddRejected(fromUser, CallOutcome.Rejected);
                            EmitEndedOnce(fromUser);
                            return;
                        }

                        SIPServerUserAgent uas;
                        lock (sipLock)
                        {
                            uas = userAgent.AcceptCall(req);
                            pendingIncomingUas = uas;
                        }

                        // hook cancellations/timeouts like you already do
                        uas.CallCancelled += (cancelUas, cancelReq) =>
                        {
                            var num = cancelUas?.CallRequest?.Header?.From?.FromURI?.User ?? fromUser;
                            if (debugMode) Console.WriteLine($"[INCOMING] Remote cancelled before answer (CANCEL). from={num}");
                            ClearPendingIncoming("remote CANCEL", num, cancelUas as SIPServerUserAgent);
                        };

                        uas.NoRingTimeout += (timeoutUas) =>
                        {
                            var num = timeoutUas?.CallRequest?.Header?.From?.FromURI?.User ?? fromUser;
                            if (debugMode) Console.WriteLine($"[INCOMING] NoRingTimeout. from={num}");
                            ClearPendingIncoming("no-ring-timeout", num, timeoutUas as SIPServerUserAgent);
                        };

                        activeCallNumber = fromUser;
                        _lastKnownCallNumber = fromUser;
                        _activeCallIsOutgoing = false;
                        _activeOutgoingAttemptId = 0;
                        Interlocked.Exchange(ref _endedOutgoingAttemptId, 0);

                        soundPlayer.StartLoop(config.RingtoneFile, config.SoundVolume);
                        _currentLoop = "incoming";

                        EmitEvent(new VRPhoneEvent
                        {
                            EventName = "incoming",
                            Number = fromUser
                        });

                        return;
                    }

                    // Everything else (SUBSCRIBE/NOTIFY/etc.) → 405
                    var notAllowed = SIPResponse.GetResponse(req, SIPResponseStatusCodesEnum.MethodNotAllowed, null);
                    await sipTransport.SendResponseAsync(notAllowed);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"SIP inbound handler error: {ex.Message}");
                    PrometheusMetricsNet.IncrementError();
                }
            };

            int localSipPort = (config.SipLocalPort > 0 && config.SipLocalPort <= 65535) ? config.SipLocalPort : 0;
            var localSipAddress = IPAddress.Parse(config.SipLocalAddress);
            // UDP channel is the simplest/most common for PBX LAN setups. TLS support can be added later if needed.
            sipTransport.AddSIPChannel(new SIPUDPChannel(new IPEndPoint(localSipAddress, localSipPort)));

            // Not exclusive: with exclusive use of the transport the user agent answers every request
            // outside a call as well, after the handler above has done so. An ACK then gets a 405, which
            // Asterisk acknowledges with the next ACK, and so on without end.
            userAgent = new SIPUserAgent(sipTransport, null, false);

            // Handle in-dialog OPTIONS that SipSorcery's dialog layer would otherwise 405.
            userAgent.OnTransactionTraceMessage += (tx, msg) =>
            {
                if (debugMode) Console.WriteLine($"[SIP-TX] {msg}");
            };

            // Intercept unhandled in-dialog requests at the transport level as a safety net.
            sipTransport.SIPBadRequestInTraceEvent += (localEP, remoteEP, msg, errorField, rawMsg) =>
            {
                if (debugMode) Console.WriteLine($"[SIP] Bad request from {remoteEP}: {msg} (field: {errorField})");
            };

            userAgent.OnDtmfTone += async (byte tone, int durationMs) =>
            {
                try
                {
                    var symbol = DtmfToneToSymbol(tone);
                    PrometheusMetricsNet.IncrementDtmfReceived(symbol);
                    if (debugMode) Console.WriteLine($"DTMF received from call: {symbol} (tone {tone}, {durationMs}ms)");

                    PlayLocalDtmfFeedback(symbol[0], toneMs: Math.Clamp(durationMs, 60, 400), gapMs: 30);

                    // publish a lightweight DTMF event for the VRChat side
                    await PublishJson(dtmfTopic, new { d = symbol, ms = durationMs }).ConfigureAwait(false);

                    EmitEvent(new VRPhoneEvent
                    {
                        EventName = "dtmf",
                        Number = symbol
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to publish DTMF: {ex.Message}");
                }
            };

            userAgent.ClientCallTrying += (uac, resp) =>
            {
                if (debugMode) Console.WriteLine($"Call trying: {(int)resp.Status} {resp.ReasonPhrase}");
            };

            userAgent.ClientCallRinging += (uac, resp) =>
            {
                if (_suppressRingback || _conferenceReconnecting)
                    return;

                var now = DateTime.UtcNow;

                // Dedup bursts
                if ((now - _lastRingingUtc).TotalMilliseconds < 300)
                    return;

                _lastRingingUtc = now;

                // 183 Session Progress is commonly "early media" (announcements, IVR, unavailable, etc.)
                // If we keep our local ringback running, it mixes with PBX audio.
                if (resp.Status == SIPResponseStatusCodesEnum.SessionProgress)
                {
                    _earlyMediaActive = true;

                    if (debugMode) Console.WriteLine($"Early media: {(int)resp.Status} {resp.ReasonPhrase} (stopping local ringback)");
                    soundPlayer.StopLoop();
                    _currentLoop = null;

                    return;
                }

                // Only play local ringback for true 180 Ringing
                if (resp.Status == SIPResponseStatusCodesEnum.Ringing)
                {
                    _earlyMediaActive = false;

                    soundPlayer.StartLoop(config.RingingFile, config.SoundVolume);
                    _currentLoop = "ringing";

                    if (debugMode) Console.WriteLine($"Call ringing: {(int)resp.Status} {resp.ReasonPhrase}");
                    EmitEvent(new VRPhoneEvent
                    {
                        EventName = "ringing",
                        Number = resp?.Header?.To?.ToURI?.User
                    });
                }
            };

            userAgent.ClientCallFailed += (uac, err, resp) =>
            {
                Console.WriteLine($"CALL FAILED: {err}");
                if (resp != null)
                    Console.WriteLine($"SIP {(int)resp.Status} {resp.ReasonPhrase}");

                CancelOutgoingTimeout("failed");
                BumpOutgoingCooldown("failed");

                EmitEndedOnce(activeCallNumber, _activeOutgoingAttemptId);
            };

            userAgent.OnCallHungup += (dialog) =>
            {
                if (debugMode) Console.WriteLine("Call hung up.");
                CancelOutgoingTimeout("hungup");
                BumpOutgoingCooldown("hungup");

                EmitEndedOnce(activeCallNumber, _activeOutgoingAttemptId);
            };

            userAgent.ClientCallAnswered += (uac, resp) =>
            {
                Console.WriteLine($"INVITE ANSWERED {(int)resp.Status} {resp.ReasonPhrase}");
                var wasConferenceReconnect = _conferenceReconnecting;
                var confRoom = _conferenceRoomNumber;
                _conferenceReconnecting = false;
                _conferenceRoomNumber = null;
                soundPlayer.StopLoop();
                _currentLoop = null;
                _earlyMediaActive = false;
                _outgoingAnswered = true;
                _hangupBlockedUntilUtc = DateTime.UtcNow + _minHangupDelay;

                if (debugMode) Console.WriteLine($"[CALL] Hangup locked until {_hangupBlockedUntilUtc:O} (answered)");

                CancelOutgoingTimeout("answered");

                EmitEvent(new VRPhoneEvent
                {
                    EventName = "incall",
                    Number = wasConferenceReconnect && !string.IsNullOrWhiteSpace(confRoom)
                        ? confRoom
                        : resp?.Header?.To?.ToURI?.User,
                    DisplayName = resp?.Header?.To?.ToName
                });
            };

            if (!string.IsNullOrWhiteSpace(config.SipUsername) &&
                !string.IsNullOrWhiteSpace(config.SipPassword) &&
                !string.IsNullOrWhiteSpace(config.SipDomain))
            {
                regUserAgent = new SIPRegistrationUserAgent(
                    sipTransport,
                    config.SipUsername,
                    config.SipPassword,
                    config.SipDomain,
                    expiry: 300);

                regUserAgent.RegistrationFailed += (uri, resp, err) =>
                {
                    Console.WriteLine($"SIP registration failed: {err}");
                    PhoneStatus.SipText = $"Failed: {err}";
                    PrometheusMetricsNet.IncrementSipRegisterFailed();
                    PrometheusMetricsNet.SetSipRegistered(false);  // track state
                };
                // No answer or a server error. The user agent keeps trying; until then the PBX does not reach us.
                regUserAgent.RegistrationTemporaryFailure += (uri, resp, err) =>
                {
                    Console.WriteLine($"SIP registration attempt failed, retrying: {err}");
                    PhoneStatus.SipText = resp == null ? "No answer from the SIP server, retrying" : $"Retrying: {err}";
                    PrometheusMetricsNet.IncrementSipRegisterFailed();
                    PrometheusMetricsNet.SetSipRegistered(false);
                };
                regUserAgent.RegistrationSuccessful += (uri, resp) =>
                {
                    PhoneStatus.SipText = $"Registered as {config.SipUsername}";
                    Console.WriteLine($"SIP registration successful for {uri}.");
                    PrometheusMetricsNet.IncrementSipRegisterSuccess();
                    PrometheusMetricsNet.SetSipRegistered(true);   // track state
                };
                regUserAgent.RegistrationRemoved += (uri, resp) =>
                {
                    Console.WriteLine($"SIP registration removed for {uri}.");
                    PhoneStatus.SipText = config.RequireDiscoveredPhone && !HasMatchedPhone ? "Waiting for the ingame phone" : "Not registered";
                    PrometheusMetricsNet.SetSipRegistered(false);
                };
            }

            // Ensure at least one snapshot exists for ingame UI.
            Calls.TryAdd("__global__", new VRPhoneState());

            // Mirror status -> control for UI consumers.
            OnStatusEvent += ev =>
            {
                var key = !string.IsNullOrWhiteSpace(ev.Number) ? ev.Number! : "__global__";

                Calls.AddOrUpdate(
                    key,
                    addValueFactory: key => VRPhoneState.FromEvent(ev, key),
                    updateValueFactory: (_, existing) => existing.Apply(ev));

                if (Calls.TryGetValue(key, out var snap))
                    OnCallUpdated?.Invoke(snap);

                _ = PublishStateUpdate(ev);
            };

            // ---- Audio Device Monitoring
            try
            {
                _audioMonitor = new AudioDeviceMonitor();
                _audioMonitor.DeviceTopologyChanged += HandleAudioDeviceTopologyChange;

                // Check initial device availability (e.g. app started with device unplugged)
                bool playbackOk = AudioDeviceMonitor.IsPlaybackDeviceAvailable(_resolvedPlaybackIndex);
                bool recordingOk = AudioDeviceMonitor.IsRecordingDeviceAvailable(_resolvedRecordingIndex);
                if (!playbackOk || !recordingOk)
                {
                    _audioDeviceLost = true;
                    Console.WriteLine($"[AUDIO] Warning: configured device not available at startup. Playback={playbackOk} Recording={recordingOk}");
                }
                ReportAudioDevices(playbackOk, recordingOk);

                if (debugMode) Console.WriteLine("[AUDIO] Device monitor started.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AUDIO] Failed to start device monitor: {ex.Message}");
            }
        }

        /// <summary>
        /// Takes over the hot-reloadable settings (Config.HotProperties) from a fresh config.
        /// Everything else keeps the values the manager was started with. If a ringtone or
        /// ringback loop is playing, it picks up a changed file or volume immediately.
        /// </summary>
        public void ApplyConfig(Config fresh)
        {
            string? oldRingtone = config.RingtoneFile;
            string? oldRinging = config.RingingFile;
            float oldVolume = config.SoundVolume;

            config.RingingFile = fresh.RingingFile;
            config.RingtoneFile = fresh.RingtoneFile;
            config.HangupFile = fresh.HangupFile;
            config.SoundVolume = fresh.SoundVolume;
            config.DebugMode = fresh.DebugMode;
            config.LogsToMqtt = fresh.LogsToMqtt;
            config.SipDisplayName = fresh.SipDisplayName;
            config.ConferenceEnabled = fresh.ConferenceEnabled;
            config.ConferenceRoom = fresh.ConferenceRoom;
            config.ConferenceInviteExtension = fresh.ConferenceInviteExtension;
            config.PhonebookEntries = fresh.PhonebookEntries;
            config.AutoSeatPhone = fresh.AutoSeatPhone;
            debugMode = fresh.DebugMode;

            var loopKind = _currentLoop;
            if (loopKind != null)
            {
                var (newFile, oldFile) = loopKind switch
                {
                    "incoming" => (config.RingtoneFile, oldRingtone),
                    "ringing"  => (config.RingingFile, oldRinging),
                    _          => ((string?)null, (string?)null)
                };

                if (!string.Equals(newFile, oldFile, StringComparison.OrdinalIgnoreCase))
                {
                    soundPlayer.StopLoop();
                    if (!string.IsNullOrWhiteSpace(newFile))
                        soundPlayer.StartLoop(newFile, config.SoundVolume);
                }
                else if (config.SoundVolume != oldVolume)
                {
                    soundPlayer.SetLoopVolume(config.SoundVolume);
                }
            }

            Console.WriteLine("[CONFIG] Live settings applied.");
        }

        public async Task ConnectAsync()
        {
            await TryConnect();
            if (mqttClient.IsConnected)
            {
                await SubscribeAll();
                ResetState();
            }
            

            // Start SIP registration loop after MQTT is up (so we can log errors).
            // With RequireDiscoveredPhone the extension is only registered while an
            // ingame phone is matched, so the PBX can route calls to another instance.
            if (regUserAgent != null)
            {
                if (config.RequireDiscoveredPhone && !HasMatchedPhone)
                {
                    PhoneStatus.SipText = "Waiting for the ingame phone";
                    Console.WriteLine("[DISCOVERY] RequireDiscoveredPhone: SIP registration deferred until an ingame phone matches.");
                }
                else
                    StartSipRegistration();
            }
            else
            {
                PhoneStatus.SipText = "No SIP account in the settings";
            }
        }

        private bool HasMatchedPhone
        {
            get { lock (_discoveryLock) { return _activeDiscoveredUuid != null; } }
        }

        private void StartSipRegistration()
        {
            if (regUserAgent == null) return;
            lock (_regLock)
            {
                if (_sipRegStarted) return;
                try
                {
                    PhoneStatus.SipText = "Registering";
                    regUserAgent.Start();
                    _sipRegStarted = true;
                    Console.WriteLine("SIP registration started.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to start SIP registration: {ex.Message}");
                }
            }
        }

        private void StopSipRegistration(string reason)
        {
            if (regUserAgent == null) return;
            lock (_regLock)
            {
                if (!_sipRegStarted) return;
                try
                {
                    // Sends a zero-expiry REGISTER so the PBX drops us immediately.
                    regUserAgent.Stop();
                    PhoneStatus.SipText = HasMatchedPhone ? "Not registered" : "Waiting for the ingame phone";
                    PrometheusMetricsNet.SetSipRegistered(false);
                    Console.WriteLine($"SIP registration stopped ({reason}).");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to stop SIP registration: {ex.Message}");
                }
                _sipRegStarted = false;
            }
        }

        public async Task DisconnectAsync()
        {
            _intentionalDisconnect = true;
            try { await mqttClient.DisconnectAsync(); }
            catch (Exception ex) { Console.WriteLine($"Failed to disconnect (MQTT): {ex.Message}"); }

            CancelIdleDelay();
            Interlocked.Exchange(ref _autoSeat, null)?.Cancel();
            StopSipRegistration("shutdown");
            try { sipTransport.Shutdown(); } catch { /* ignore */ }
            try { (sipTransport as IDisposable)?.Dispose(); } catch { /* ignore */ }
            try { dtmfGenerator.Dispose(); } catch { }
            try { soundPlayer.Dispose(); } catch { }
            try { (audioEncoder as IDisposable)?.Dispose(); } catch { }
            try { _audioMonitor?.Dispose(); } catch { }
            _audioMonitor = null;
            StopDiscoveryWatchdog();
            RtpStats.Detach();
            PhoneStatus.Reset();
            PrometheusMetricsNet.SetMqttConnected(false);
        }

        private async Task TryConnect()
        {
            try { await mqttClient.ConnectAsync(mqttOptions); }
            catch (Exception ex) { 
                Console.WriteLine($"MQTT connection failed: {ex.Message}");
                PrometheusMetricsNet.IncrementError();
            }
        }

        private async Task SubscribeAll()
        {
            Console.WriteLine("Subscribing to command topic: " + commandTopic);
            Console.WriteLine("Subscribing to discovery topic: " + discoveryTopic);

            await mqttClient.SubscribeAsync(commandTopic);
            await mqttClient.SubscribeAsync(discoveryTopic);
        }

        // ---------------- DISCOVERY ----------------

        private bool IsDiscoveryTopic(string topic)
        {
            // discoveryTopic ends with "/#", strip it to get the prefix
            var prefix = discoveryTopic[..^1]; // e.g. "udonmqtt/vrphone/discovery/"
            return topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private string? ExtractUuidFromDiscoveryTopic(string topic)
        {
            // discoveryTopic ends with "/#", strip "#" to get prefix: "udonmqtt/vrphone/discovery/"
            var prefix = discoveryTopic[..^1];
            if (!topic.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            // Extract the UUID portion after the prefix
            var uuid = topic[prefix.Length..];
            return string.IsNullOrWhiteSpace(uuid) ? null : uuid;
        }

        private void HandleDiscoveryMessage(string topic, byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return;

            // Extract UUID from topic path: "udonmqtt/vrphone/discovery/{uuid}"
            var uuid = ExtractUuidFromDiscoveryTopic(topic);
            if (string.IsNullOrWhiteSpace(uuid))
            {
                if (debugMode) Console.WriteLine($"[DISCOVERY] Could not extract UUID from topic: {topic}");
                return;
            }

            string text;
            try
            {
                text = Encoding.UTF8.GetString(payload);
                if (string.IsNullOrWhiteSpace(text)) return;
            }
            catch { return; }

            // Tag discovery format: "p<stateTopic>,<commandTopic>,<playerName>" — name last, unrestricted.
            DiscoveredPhone? phone = DiscoveredPhone.FromTag(text);
            if (phone == null)
            {
                if (debugMode) Console.WriteLine($"[DISCOVERY] Ignoring malformed discovery payload: {text}");
                return;
            }
            // UUID comes from topic, not payload
            phone.Uuid = uuid;

            bool isOurs = string.Equals(phone.ActivePlayer, config.PlayerName, StringComparison.OrdinalIgnoreCase);

            if (debugMode)
                Console.WriteLine($"[DISCOVERY] Phone '{phone.Uuid}' activePlayer='{phone.ActivePlayer}' match={isOurs}");

            bool newMatch = false;
            bool lostMatch = false;

            lock (_discoveryLock)
            {
                phone.LastSeen = DateTime.UtcNow;
                DiscoveredPhones.AddOrUpdate(phone.Uuid!, _ => phone, (_, _) => phone);

                if (isOurs)
                {
                    // If the same phone is already active, treat as keep-alive
                    if (string.Equals(_activeDiscoveredUuid, phone.Uuid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (debugMode)
                            Console.WriteLine($"[DISCOVERY] Keep-alive for already matched phone '{phone.Uuid}'");
                        RestartDiscoveryWatchdog();
                    }
                    else
                    {
                        _activeDiscoveredUuid = phone.Uuid;
                        Console.WriteLine($"[DISCOVERY] Matched phone '{phone.Uuid}' for player '{config.PlayerName}'");
                        RestartDiscoveryWatchdog();
                        newMatch = true;
                    }
                    PhoneStatus.SetPhoneMatched(true);
                }
                else if (string.Equals(_activeDiscoveredUuid, phone.Uuid, StringComparison.OrdinalIgnoreCase))
                {
                    // Phone we were matched to is no longer ours (player changed)
                    _activeDiscoveredUuid = null;
                    StopDiscoveryWatchdog();
                    PhoneStatus.SetPhoneMatched(false);
                    lostMatch = true;
                    if (debugMode)
                        Console.WriteLine($"[DISCOVERY] Phone '{phone.Uuid}' is no longer matched to us.");
                }
            }

            if (newMatch)
            {
                ScheduleAutoSeat();
                WarnOnTopicMismatch(phone);

                // Synchronize the newly matched phone: it shows the running call, or is reset when there is none.
                var running = _runningCall;
                if (running != null)
                    try { OnStatusEvent?.Invoke(running); } catch (Exception ex) { Console.WriteLine($"OnStatusEvent handler error: {ex.Message}"); }
                else
                    EmitEvent(new VRPhoneEvent
                    {
                        EventName = "reset",
                        Number = "_"
                    });
            }

            if (config.RequireDiscoveredPhone)
            {
                if (isOurs)
                    StartSipRegistration();      // no-op if already registered
                else if (lostMatch)
                    StopSipRegistration("phone unmatched");
            }

            try { OnPhoneDiscovered?.Invoke(phone, isOurs); } catch { }
        }

        private void RestartDiscoveryWatchdog()
        {
            var timer = _discoveryWatchdog;
            if (timer != null)
            {
                try { timer.Change(_discoveryTimeout, Timeout.InfiniteTimeSpan); return; }
                catch (ObjectDisposedException) { /* timer was disposed externally, recreate */ }
            }
            _discoveryWatchdog = new System.Threading.Timer(OnDiscoveryWatchdogElapsed, null, _discoveryTimeout, Timeout.InfiniteTimeSpan);
        }

        private void StopDiscoveryWatchdog()
        {
            try { _discoveryWatchdog?.Dispose(); } catch { }
            _discoveryWatchdog = null;
        }

        private void OnDiscoveryWatchdogElapsed(object? state)
        {
            DiscoveredPhone? deadPhone = null;
            string? deadUuid = null;

            lock (_discoveryLock)
            {
                var uuid = _activeDiscoveredUuid;
                if (uuid == null) return;

                // Double-check against LastSeen in case a message arrived just before the timer fired.
                if (DiscoveredPhones.TryGetValue(uuid, out var phone) &&
                    (DateTime.UtcNow - phone.LastSeen) < _discoveryTimeout)
                {
                    // Not actually stale — reschedule for the remaining time.
                    var remaining = _discoveryTimeout - (DateTime.UtcNow - phone.LastSeen);
                    RestartDiscoveryWatchdog();
                    return;
                }

                Console.WriteLine($"[DISCOVERY] Phone '{uuid}' timed out (no discovery for {_discoveryTimeout.TotalSeconds}s). Assuming dead.");
                _activeDiscoveredUuid = null;
                StopDiscoveryWatchdog();
                PhoneStatus.SetPhoneMatched(false);
                deadUuid = uuid;
                deadPhone = phone;
            }

            if (config.RequireDiscoveredPhone)
                StopSipRegistration("discovery timeout");

            // Fire event outside lock to avoid potential deadlocks.
            try { OnPhoneDiscovered?.Invoke(deadPhone ?? new DiscoveredPhone { Uuid = deadUuid }, false); } catch { }
        }

        /// <summary>
        /// Topics are fixed at startup from md5(PlayerName); if the matched phone announces
        /// different ones, the config PlayerName does not exactly match the ingame display name.
        /// </summary>
        private void WarnOnTopicMismatch(DiscoveredPhone phone)
        {
            bool commandOk = string.IsNullOrWhiteSpace(phone.CommandTopic) ||
                             string.Equals(phone.CommandTopic, commandTopic, StringComparison.Ordinal);
            bool stateOk = string.IsNullOrWhiteSpace(phone.StateTopic) ||
                           string.Equals(phone.StateTopic, stateTopic, StringComparison.Ordinal);
            PhoneStatus.PhoneWrongName = !(commandOk && stateOk);
            if (commandOk && stateOk) return;

            Console.WriteLine(
                $"[DISCOVERY] WARNING: matched phone announced command='{phone.CommandTopic}' state='{phone.StateTopic}' " +
                $"but this helper uses command='{commandTopic}' state='{stateTopic}'. " +
                $"The phone will NOT be reachable. Check that PlayerName '{config.PlayerName}' exactly matches " +
                $"the ingame display name (the topic hash is case-sensitive).");
        }

        private static string Md5Hex(string input)
            => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

        private void PlayLocalDtmfFeedback(char digit, int toneMs = 120, int gapMs = 40)
        {
            // Local DTMF feedback MUST NOT backlog during early media.
            // So: when early media is active, preempt by resetting the generator
            // (flush queue + stop any pending playback) and play only the latest digit.
            lock (_dtmfLocalLock)
            {
                if (_earlyMediaActive)
                {
                    ResetDtmfGenerator("local dtmf preempt (early media)");
                }

                dtmfGenerator.EnqueueDigit(digit, toneMs: toneMs, gapMs: gapMs);
            }
        }
        private void ResetDtmfGenerator(string reason)
        {
            if (debugMode)
                Console.WriteLine($"[DTMF] Resetting generator (reason: {reason})");

            dtmfGenerator.Reset();
        }

        private void StartOutgoingCallBackground(string number)
        {
            lock (_callTaskLock)
            {
                // cancel any previous attempt task (shouldn't normally happen due to your guards)
                try { _activeCallCts?.Cancel(); } catch { }
                try { _activeCallCts?.Dispose(); } catch { }

                _activeCallCts = new CancellationTokenSource();
                _cancelRequested = false;

                var ct = _activeCallCts.Token;

                _activeCallTask = Task.Run(async () =>
                {
                    try
                    {
                        await PlaceCall(number, ct).ConfigureAwait(false);

                        // If an "end" arrived while we were setting up, cancel immediately.
                        if (_cancelRequested && (userAgent.IsCalling || userAgent.IsRinging) && !userAgent.IsCallActive)
                        {
                            if (debugMode) Console.WriteLine("[CALL] Cancel requested during dial -> sending CANCEL now.");
                            try { userAgent.Cancel(); } catch { }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (debugMode) Console.WriteLine("[CALL] Outgoing call task cancelled.");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CALL] Outgoing call task failed: {ex.Message}");
                        try { await PublishError(ex.Message, new VRPhoneCMD { Command = "call", Number = number }).ConfigureAwait(false); } catch { }
                        try { EmitEndedOnce(number, _activeOutgoingAttemptId); } catch { }
                    }
                });
            }
        }

        private bool CanStartOutgoingCall(out TimeSpan wait)
        {
            var now = DateTime.UtcNow;
            if (now < _nextAllowedOutgoingUtc)
            {
                wait = _nextAllowedOutgoingUtc - now;
                return false;
            }

            wait = TimeSpan.Zero;
            return true;
        }

        private bool IsSelfUser(string? user)
        {
            if (string.IsNullOrWhiteSpace(user)) return false;

            return !string.IsNullOrWhiteSpace(config.SipUsername) &&
                   string.Equals(user.Trim(), config.SipUsername.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when a SIP call is genuinely active from our perspective.
        /// SipSorcery's userAgent.IsCallActive can remain stale-true after
        /// hanging up incoming (UAS) calls until the remote BYE response
        /// arrives. This also checks our own media session state so it
        /// correctly returns false after we've initiated cleanup.
        /// </summary>
        private bool IsCallSessionActive
        {
            get
            {
                if (!userAgent.IsCallActive)
                    return false;
                lock (sipLock)
                {
                    return activeMediaSession != null;
                }
            }
        }

        private void BumpOutgoingCooldown(string reason, TimeSpan? cooldownOverride = null)
        {
            var cd = cooldownOverride ?? _outgoingCooldown;
            var until = DateTime.UtcNow + cd;

            if (until > _nextAllowedOutgoingUtc)
                _nextAllowedOutgoingUtc = until;

            if (debugMode)
                Console.WriteLine($"[CALL] Cooldown applied/extended ({reason}) until {_nextAllowedOutgoingUtc:O}");
        }

        private void CancelOutgoingTimeout(string reason)
        {
            var cts = Interlocked.Exchange(ref _callTimeoutCts, null);
            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                    cts.Dispose();
                    if (debugMode) Console.WriteLine($"[CALL] Outgoing timeout cancelled ({reason})");
                }
                catch { /* ignore */ }
            }
        }

        private void StartOutgoingTimeout(int attemptId, string? number)
        {
            CancelOutgoingTimeout("restart");
            _callTimeoutCts = new CancellationTokenSource();
            _earlyMediaActive = false;
            var token = _callTimeoutCts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_outgoingCallTimeout, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    // Only apply to the same call attempt; ignore if a newer call started.
                    if (attemptId != _callAttemptId) return;

                    // Only auto-cancel if not answered yet.
                    if (!_outgoingAnswered && !userAgent.IsCallActive)
                    {
                        if (debugMode) Console.WriteLine($"[CALL] Outgoing call timeout reached -> cancelling ({number})");

                        try
                        {
                            userAgent.Cancel();
                        }
                        catch
                        {
                            try { userAgent.Hangup(); } catch { /* ignore */ }
                        }

                        EmitEndedOnce(number, attemptId);

                        // shorter cooldown for cancel/timeout
                        BumpOutgoingCooldown("timeout", _cancelCooldown);
                    }
                }
                catch (TaskCanceledException) { /* normal */ }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CALL] Timeout task error: {ex.Message}");
                }
            });
        }

        // The last state of the running call, sent again to a phone that is matched during it.
        private VRPhoneEvent? _runningCall;

        private void EmitEvent(VRPhoneEvent ev)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(ev?.EventName))
                {
                    // dtmf and sipmsg are informational and don't affect call state;
                    // updating the gauge for them would incorrectly zero-out the real state.
                    // A reset leaves the phone idle, except when it only greets a phone that came
                    // back during a call: the call goes on.
                    bool resetInCall = ev.EventName == "reset" && activeMediaSession != null;
                    if (ev.EventName != "dtmf" && ev.EventName != "sipmsg" && !resetInCall)
                    {
                        string state = ev.EventName == "reset" ? "idle" : ev.EventName;
                        _runningCall = state is "dialing" or "ringing" or "incoming" or "incall" ? ev : null;
                        PhoneStatus.CallState = state;
                        PrometheusMetricsNet.SetCallState(state);
                        RecordCallHistory(ev);
                        CancelIdleDelay();
                    }
                }

                OnStatusEvent?.Invoke(ev);
            }
            catch (Exception ex)
            {
                PrometheusMetricsNet.IncrementError();
                Console.WriteLine($"OnStatusEvent handler error: {ex.Message}");
            }
        }

        /// <summary>Feeds the Status tab's "Last calls" list off the state machine.
        /// Attempts rejected before they ring never reach here — those are recorded
        /// directly in the INVITE handler.</summary>
        private static void RecordCallHistory(VRPhoneEvent ev)
        {
            switch (ev.EventName)
            {
                case "incoming":
                    CallHistory.Begin(outgoing: false, ev.Number, ev.DisplayName);
                    break;
                case "dialing":
                    CallHistory.Begin(outgoing: true, ev.Number, ev.DisplayName);
                    break;
                case "incall":
                    CallHistory.MarkAnswered();
                    break;
                // "ended" is the normal finaliser; "idle" and "reset" are belt-and-braces
                // for the paths that skip it. CallHistory.Complete() is idempotent.
                case "ended":
                case "idle":
                case "reset":
                    CallHistory.Complete();
                    break;
            }
        }

        private void ScheduleIdleAfterEnded()
        {
            CancelIdleDelay();
            var cts = new CancellationTokenSource();
            _idleDelayCts = cts;
            var token = cts.Token;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) return;

                    if (debugMode) Console.WriteLine("[STATE] Emitting idle after ended delay.");

                    EmitEvent(new VRPhoneEvent
                    {
                        EventName = "idle",
                        Number = "_"
                    });
                }
                catch (TaskCanceledException) { /* normal — a new state arrived before idle fired */ }
                catch (Exception ex)
                {
                    Console.WriteLine($"[STATE] Idle delay task error: {ex.Message}");
                }
            });
        }

        private void CancelIdleDelay()
        {
            var cts = Interlocked.Exchange(ref _idleDelayCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); cts.Dispose(); }
                catch { /* ignore */ }
            }
        }

        private void ResetState()
        {
            // Reset all transient state flags.
            _earlyMediaActive = false;
            _suppressRingback = false;
            _outgoingAnswered = false;
            _activeCallIsOutgoing = false;
            _audioDeviceLost = false;
            _conferencePending = false;
            _conferenceReconnecting = false;
            _conferenceRoomNumber = null;

            // Hard reset: stop audio, tear down SIP state, clear cached call info, cleanup media.
            try
            {
                soundPlayer.StopLoop();
                _currentLoop = null;
            }
            catch { /* ignore */ }

            // Reject any pending incoming call first (server UAS object).
            try
            {
                SIPServerUserAgent? uas;
                lock (sipLock)
                {
                    uas = pendingIncomingUas;
                    pendingIncomingUas = null;
                }

                if (uas != null)
                {
                    try { uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null, null); }
                    catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }

            // Cancel outgoing call attempt or hang up active dialog.
            try
            {
                if (userAgent.IsCalling || userAgent.IsCallActive)
                {
                    try { userAgent.Hangup(); } catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }

            // Cleanup media session regardless of SIP state flags.
            try
            {
                CleanupActiveSession();
            }
            catch { /* ignore */ }

            // Reset anti-spam timers
            _hangupBlockedUntilUtc = DateTime.MinValue;
            // Reset local state
            activeCallNumber = null;

            // Optional: also clear snapshots so UI doesn't show stale calls.
            try
            {
                Calls.Clear();
                Calls.TryAdd("__global__", new VRPhoneState());
            }
            catch { /* ignore */ }

            ResetDtmfGenerator("Phone Reset");
            CancelOutgoingTimeout("reset");
            BumpOutgoingCooldown("reset");

            EmitEvent(new VRPhoneEvent
            {
                EventName = "reset",
                Number = "_" // VRC expects state and number as non-null
            });
        }

        private void ForceSipOffline(string reason)
        {
            lock (_sipOfflineLock)
            {
                try
                {
                    if (debugMode) Console.WriteLine($"[SIP] Forcing SIP offline (reason: {reason})");

                    // Stop any local audio immediately.
                    try { soundPlayer.StopLoop(); } catch { /* ignore */ }
                    _currentLoop = null;

                    // Reject any pending incoming call.
                    try
                    {
                        SIPServerUserAgent? uas;
                        lock (sipLock)
                        {
                            uas = pendingIncomingUas;
                            pendingIncomingUas = null;
                        }

                        if (uas != null)
                        {
                            try { uas.Reject(SIPResponseStatusCodesEnum.ServiceUnavailable, null, null); }
                            catch { /* ignore */ }
                        }
                    }
                    catch { /* ignore */ }

                    // Cancel or hang up outgoing/active calls.
                    try
                    {
                        if (userAgent.IsCallActive)
                        {
                            try { userAgent.Hangup(); } catch { /* ignore */ }
                        }
                        else if (userAgent.IsCalling || userAgent.IsRinging)
                        {
                            try { userAgent.Cancel(); }
                            catch
                            {
                                try { userAgent.Hangup(); } catch { /* ignore */ }
                            }
                        }
                    }
                    catch { /* ignore */ }

                    // Tear down media in any case.
                    try { CleanupActiveSession(); } catch { /* ignore */ }

                    // Clear transient flags so we don't "resume" weirdly after reconnect.
                    _earlyMediaActive = false;
                    _suppressRingback = true;
                    _outgoingAnswered = false;
                    _activeCallIsOutgoing = false;
                    _conferencePending = false;
                    _conferenceReconnecting = false;
                    _conferenceRoomNumber = null;

                    CancelOutgoingTimeout("mqtt offline");
                    _outgoingAttemptInFlight = false;

                    activeCallNumber = null;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SIP] ForceSipOffline error: {ex.Message}");
                }
            }
        }

        private void EmitEndedOnce(string? number, int? attemptId = null)
        {
            if (_conferencePending)
            {
                if (debugMode) Console.WriteLine("[CONF] Suppressing ended during conference setup.");
                _earlyMediaActive = false;
                _outgoingAnswered = false;
                _suppressRingback = true;
                CancelOutgoingTimeout("conference");
                try { soundPlayer.StopLoop(); _currentLoop = null; } catch { }
                CleanupActiveSession();
                return;
            }

            // Stale-attempt guard: a late "ended" for an outgoing attempt that has since
            // been superseded by a newer attempt must not tear down / overwrite the call
            // that is now live. Without this, a cancelled dial's delayed callback (or, in
            // the field, a leaked second controller's no-answer timeout) emitted ended+idle
            // over an active call and the prop showed it as ended. attemptId 0 = incoming/
            // unknown direction, which has no newer-attempt notion and is left to the
            // time-based dedupe below.
            if (attemptId.HasValue && attemptId.Value != 0
                && attemptId.Value != _activeOutgoingAttemptId
                && (_outgoingAttemptInFlight || IsCallSessionActive))
            {
                if (debugMode)
                    Console.WriteLine($"[ENDED] Suppressing stale ended for attempt {attemptId.Value} (current outgoing={_activeOutgoingAttemptId}, inFlight={_outgoingAttemptInFlight}, active={IsCallSessionActive}).");
                return;
            }

            var endedNumber =
                !string.IsNullOrWhiteSpace(number) ? number :
                !string.IsNullOrWhiteSpace(activeCallNumber) ? activeCallNumber :
                _lastKnownCallNumber ??
                "unknown";

            if (debugMode)
                Console.WriteLine($"[ENDED] num={endedNumber} outgoing={_activeCallIsOutgoing} attempt={attemptId} endedId={_endedOutgoingAttemptId}");

            var now = DateTime.UtcNow;
            var nowTicks = now.Ticks;

            _earlyMediaActive = false;
            _outgoingAnswered = false;
            _suppressRingback = true;
            _conferenceReconnecting = false;
            _conferenceRoomNumber = null;

            CancelOutgoingTimeout("ended");
            BumpOutgoingCooldown("ended");

            // If an attemptId is provided, ALWAYS use attempt-id dedupe.
            // (Callbacks can arrive after flags like _activeCallIsOutgoing were already cleared.)
            if (attemptId.HasValue && attemptId.Value != 0)
            {
                var id = attemptId.Value;
                if (Interlocked.Exchange(ref _endedOutgoingAttemptId, id) == id)
                    return;
            }
            else
            {
                // Time-based dedupe for incoming/unknown direction (thread-safe).
                var prev = Interlocked.Read(ref _lastEndedTicks);
                if (prev != 0 && (nowTicks - prev) < TimeSpan.FromMilliseconds(800).Ticks)
                    return;
            }

            // Stamp time for *all* cases so fallback paths won't re-emit.
            Interlocked.Exchange(ref _lastEndedTicks, nowTicks);

            EmitEvent(new VRPhoneEvent
            {
                EventName = "ended",
                Number = endedNumber
            });

            soundPlayer.StopLoop();
            _currentLoop = null;
            soundPlayer.PlayOnce(config.HangupFile, config.SoundVolume);

            _hangupBlockedUntilUtc = DateTime.MinValue;
            activeCallNumber = null;

            _outgoingAttemptInFlight = false;
            _activeCallIsOutgoing = false;

            CleanupActiveSession();

            ScheduleIdleAfterEnded();
        }

        // ---------------- COMMANDS ----------------

        private async Task HandleCommandMessage(String topic, byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return;

            if (debugMode)
                Console.WriteLine($"CMD raw payload on '{topic}': {BitConverter.ToString(payload)}");

            string text;
            try
            {
                text = Encoding.UTF8.GetString(payload);
                if (string.IsNullOrWhiteSpace(text)) return;
            }
            catch (Exception ex)
            {
                await PublishError($"Invalid command payload: {ex.Message}");
                return;
            }

            // Tag command format: single-char tag + optional argument (see VRPhoneCMD.FromTag).
            VRPhoneCMD? cmd = VRPhoneCMD.FromTag(text);
            if (cmd == null)
            {
                await PublishError($"Unknown command tag '{text[0]}'.");
                return;
            }

            try
            {
                await Execute(cmd, CancellationToken.None);
                await PublishAck(cmd);
            }
            catch (Exception ex)
            {
                await PublishError(ex.Message, cmd);
            }
        }

        private async Task Execute(VRPhoneCMD cmd, CancellationToken ct)
        {
            var c = cmd.Command.Trim().ToLower();

            switch (c)
            {
                case "call":
                    if (string.IsNullOrWhiteSpace(cmd.Number))
                        throw new ArgumentException("Missing 'number' for command 'call'.");

                    if (_outgoingAttemptInFlight || userAgent.IsCalling || IsCallSessionActive)
                        throw new InvalidOperationException("Call already in progress.");

                    lock (sipLock)
                    {
                        if (pendingIncomingUas != null)
                            throw new InvalidOperationException("Incoming call pending. Answer or reject first.");
                    }

                    if (!CanStartOutgoingCall(out var wait))
                        throw new InvalidOperationException($"Call rate-limited. Try again in {Math.Ceiling(wait.TotalSeconds)}s.");

                    _outgoingAttemptInFlight = true;
                    StartOutgoingCallBackground(cmd.Number!);
                    return;

                case "hangup":
                case "end":
                case "reject":
                    HangupActive();
                    return;

                case "answer":
                    await AnswerPendingIncoming(ct).ConfigureAwait(false);
                    return;

                case "transfer":
                    if (_conferencePending || _conferenceReconnecting)
                        throw new InvalidOperationException("Transfer not allowed while conference setup is in progress.");
                    if (string.IsNullOrWhiteSpace(cmd.Number))
                        throw new ArgumentException("Missing 'number' for command 'transfer'.");
                    await BlindTransfer(cmd.Number!, ct).ConfigureAwait(false);
                    return;

                case "dtmf":
                    var digits = !string.IsNullOrWhiteSpace(cmd.Digits) ? cmd.Digits : cmd.Number;
                    if (string.IsNullOrWhiteSpace(digits))
                        throw new ArgumentException("Missing 'digits' (or 'number') for command 'dtmf'.");
                    foreach (var ch in digits!.Trim())
                    {
                        PlayLocalDtmfFeedback(ch, toneMs: 120, gapMs: 40);
                    }

                    await SendDtmfDigits(digits!, ct).ConfigureAwait(false);
                    return;

                case "reset":
                    ResetState();
                    ScheduleAutoSeat();     // the phone greets with a reset whenever its client joined
                    return;

                case "startconference":
                    if (_conferencePending || _conferenceReconnecting)
                        throw new InvalidOperationException("Conference setup already in progress.");
                    if (!config.ConferenceEnabled)
                        throw new InvalidOperationException("Conference feature is disabled in settings.");
                    if (string.IsNullOrWhiteSpace(cmd.Number))
                        throw new ArgumentException("Missing 'number' for command 'startconference'.");
                    if (string.IsNullOrWhiteSpace(config.ConferenceRoom))
                        throw new InvalidOperationException("ConferenceRoom is not configured.");
                    if (!IsCallSessionActive)
                        throw new InvalidOperationException("No active call to conference.");
                    await StartConference(cmd.Number!, ct).ConfigureAwait(false);
                    return;

                case "heartbeat":
                    // Bare liveness tag — the prop refreshes its maintenance deadline on it.
                    await PublishText(stateTopic, "h").ConfigureAwait(false);
                    return;

                default:
                    throw new ArgumentException($"Unknown command '{cmd.Command}'.");
            }
        }

        private async Task PlaceCall(string numberOrUri, CancellationToken ct)
        {
            if (!_mqttOnline)
                throw new InvalidOperationException("MQTT is offline; SIP is disabled.");

            if (userAgent.IsCalling || IsCallSessionActive)
                throw new InvalidOperationException("A call is already in progress.");

            if (pendingIncomingUas != null)
                throw new InvalidOperationException("Incoming call pending. Answer or reject first.");

            var destination = NormaliseDestination(numberOrUri);
            activeCallNumber = numberOrUri;
            _lastKnownCallNumber = numberOrUri;

            _cancelBlockedUntilUtc = DateTime.UtcNow + _minCancelDelay;
            _hangupBlockedUntilUtc = DateTime.UtcNow + _minHangupDelay;

            if (debugMode)
            {
                Console.WriteLine($"[CALL] Cancel locked until {_cancelBlockedUntilUtc:O}");
                Console.WriteLine($"[CALL] Hangup locked until {_hangupBlockedUntilUtc:O}");
            }

            // Apply cooldown immediately so "call+hangup+call+hangup" can't be spammed.
            BumpOutgoingCooldown("dial");

            // Track this outgoing attempt and arm the "no answer" timeout.
            var attemptId = Interlocked.Increment(ref _callAttemptId);

            // allow this attempt to emit ended once
            Interlocked.Exchange(ref _endedOutgoingAttemptId, 0);

            _activeOutgoingAttemptId = attemptId;
            _outgoingAttemptInFlight = true;
            _activeCallIsOutgoing = true;
            _outgoingAnswered = false;

            StartOutgoingTimeout(attemptId, activeCallNumber);

            if (!_conferenceReconnecting)
            {
                EmitEvent(new VRPhoneEvent
                {
                    EventName = "dialing",
                    Number = numberOrUri
                });
            }

            var session = CreateMediaSession(acceptRtpFromAny: true);

            lock (sipLock) { activeMediaSession = session; }

            var domain = !string.IsNullOrWhiteSpace(config.SipDomain) ? config.SipDomain : config.SipServer;

            var localIp = IPAddress.Parse(config.SipLocalAddress);

            // Create SDP offer ourselves so we can fix BOTH c= and o=
            var offer = session.CreateOffer(localIp);
            // The user agent does this only for offers of its own. Without it the session refuses the answer.
            session.SetLocalDescription(SdpType.offer, offer);
            offer.Connection.ConnectionAddress = localIp.ToString(); // c=
            offer.AddressOrHost = localIp.ToString();                // o=

            // Display name matters in FreePBX flows sometimes.
            var displayName = string.IsNullOrWhiteSpace(config.SipDisplayName) ? config.SipUsername : config.SipDisplayName;

            var fromUri = $"sip:{config.SipUsername}@{domain}";
            var toUri = destination;

            string? routeSet = null;
            if (!string.IsNullOrWhiteSpace(config.SipServer))
                routeSet = $"<sip:{config.SipServer};lr>";

            // Headers that commonly help FreePBX treat you like a normal endpoint.
            var customHeaders = new List<string>
            {
                $"P-Preferred-Identity: \"{displayName}\" <{fromUri}>",
                $"P-Asserted-Identity: \"{displayName}\" <{fromUri}>"
            };
            var cd = new SIPCallDescriptor(
                username: config.SipUsername,
                password: config.SipPassword,
                uri: destination,
                from: $"\"{displayName}\" <{fromUri}>",
                to: toUri,
                routeSet: routeSet,
                customHeaders: customHeaders,
                authUsername: config.SipUsername,
                callDirection: SIPCallDirection.Out,
                contentType: "application/sdp",
                content: offer.ToString(),
                mangleIPAddress: null
            );

            _earlyMediaActive = false;
            _suppressRingback = false;
            _outgoingAnswered = false;

            ct.ThrowIfCancellationRequested();
            PrometheusMetricsNet.IncrementSipInviteOut();

            bool ok = await userAgent.Call(cd, session).ConfigureAwait(false);

            if (!ok)
            {
                CleanupActiveSession();
                throw new Exception($"Call attempt to '{destination}' failed.");
            }
        }

        private async Task AnswerPendingIncoming(CancellationToken ct)
        {
            if (!_mqttOnline)
                throw new InvalidOperationException("MQTT is offline; SIP is disabled.");

            SIPServerUserAgent? uas;
            _activeCallIsOutgoing = false;

            lock (sipLock)
            {
                uas = pendingIncomingUas;
                pendingIncomingUas = null;
            }

            if (uas == null)
                throw new InvalidOperationException("No incoming call to answer.");

            var session = CreateMediaSession(acceptRtpFromAny: true);
            lock (sipLock) { activeMediaSession = session; }

            if (!await userAgent.Answer(uas, session).ConfigureAwait(false))
            {
                soundPlayer.StopLoop();
                _currentLoop = null;
                CleanupActiveSession();
                EmitEndedOnce(uas.CallRequest?.Header?.From?.FromURI?.User);
                throw new Exception("The call could not be answered.");
            }

            _hangupBlockedUntilUtc = DateTime.UtcNow + _minHangupDelay;
            if (debugMode) Console.WriteLine($"[CALL] Hangup locked until {_hangupBlockedUntilUtc:O} (answered)");

            soundPlayer.StopLoop();
            _currentLoop = null;

            if (userAgent.IsCallActive)
                {
                EmitEvent(new VRPhoneEvent
                {
                    EventName = "incall",
                    Number = uas.CallRequest?.Header?.From?.FromURI?.User,
                    DisplayName = uas.CallRequest?.Header?.From?.FromName
                });
            }
        }

        private void RejectPendingIncoming()
        {
            SIPServerUserAgent? uas;
            lock (sipLock)
            {
                uas = pendingIncomingUas;
                pendingIncomingUas = null;
            }

            if (uas == null) return;

            BumpOutgoingCooldown("reject incoming");

            try
            {
                uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null, null);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Reject incoming failed: {ex.Message}");
            }

            EmitEndedOnce(uas.CallRequest?.Header?.From?.FromURI?.User);
        }

        private void ClearPendingIncoming(string reason, string? number = null, SIPServerUserAgent? uas = null)
        {
            SIPServerUserAgent? cleared = null;

            lock (sipLock)
            {
                // Only clear if it matches (prevents races if a new call arrived).
                if (uas == null || ReferenceEquals(pendingIncomingUas, uas))
                {
                    cleared = pendingIncomingUas;
                    pendingIncomingUas = null;
                }
            }

            if (debugMode)
                Console.WriteLine($"[INCOMING] Pending call cleared ({reason}).");

            // Stop ringtone loop if it was our incoming ringtone.
            try
            {
                soundPlayer.StopLoop();
                _currentLoop = null;
            }
            catch { /* ignore */ }

            // Clear number state if it referred to this call.
            if (!string.IsNullOrWhiteSpace(number) &&
                string.Equals(activeCallNumber, number, StringComparison.OrdinalIgnoreCase))
            {
                activeCallNumber = null;
            }

            // Also clear if we were just "in incoming state".
            activeCallNumber = null;

            // Ensure busy state is gone for next INVITE.
            CleanupActiveSession();

            // Tell VRChat/UI the call ended (dedup logic inside).
            EmitEndedOnce(number);
        }

        private void HangupActive()
        {
            // Snapshot the number and its owning attempt together so the ended event we
            // emit in the finally block reports the call we are actually tearing down —
            // not a number/attempt pair that drifted apart if state moved on meanwhile.
            string lastNumber = activeCallNumber ?? "unknown";
            int attemptSnapshot = _activeOutgoingAttemptId;
            bool endedByReject = false;
            var now = DateTime.UtcNow;

            // Debounce repeated end/hangup
            if ((now - _lastHangupCmdUtc) < _hangupCommandDebounce)
                return;
            _lastHangupCmdUtc = now;

            // Remember cancel requested even if dial task is still running
            _cancelRequested = true;

            // Also cancel any in-flight call setup work
            lock (_callTaskLock)
            {
                try { _activeCallCts?.Cancel(); } catch { }
            }

            bool isInProgressOutgoing = userAgent.IsCalling || userAgent.IsRinging; // ringing here is UA state
            bool isEstablished = userAgent.IsCallActive;

            // ---- Locking rules:
            // - If call is established: enforce the longer hangup lock
            // - If call is still dialing/ringing: enforce the short cancel lock
            if (isEstablished && now < _hangupBlockedUntilUtc)
            {
                var remainingMs = (_hangupBlockedUntilUtc - now).TotalMilliseconds;
                throw new InvalidOperationException($"Hangup blocked for {Math.Ceiling(remainingMs / 1000.0)}s.");
            }
            if (isInProgressOutgoing && !isEstablished && now < _cancelBlockedUntilUtc)
            {
                var remainingMs = (_cancelBlockedUntilUtc - now).TotalMilliseconds;
                throw new InvalidOperationException($"Cancel blocked for {Math.Ceiling(remainingMs / 1000.0)}s.");
            }

            // Hangup will proceed — abort any in-progress conference setup now so
            // EmitEndedOnce fires immediately rather than waiting for StartConference's catch block.
            _conferencePending = false;
            _conferenceReconnecting = false;
            _conferenceRoomNumber = null;

            try
            {
                if (isEstablished)
                {
                    BumpOutgoingCooldown("hangup requested");
                    userAgent.Hangup();
                }
                else if (isInProgressOutgoing)
                {
                    BumpOutgoingCooldown("cancel requested", _cancelCooldown);
                    // Cancel can throw or no-op if the INVITE transaction has already
                    // moved past the cancellable window; fall back to Hangup so a
                    // half-set-up outgoing call is still torn down (mirrors the no-answer
                    // timeout path) instead of being left as an un-endable zombie.
                    try { userAgent.Cancel(); }
                    catch { try { userAgent.Hangup(); } catch { /* ignore */ } }
                }
                else
                {
                    lock (sipLock)
                    {
                        if (pendingIncomingUas != null)
                        {
                            endedByReject = true;
                        }
                    }
                    if (endedByReject)
                    {
                        RejectPendingIncoming();
                    }
                    else if (_outgoingAttemptInFlight || IsCallSessionActive)
                    {
                        // An outgoing attempt is mid-setup (SIP UA not yet reporting
                        // IsCalling/IsRinging) or a session exists that the UA state
                        // missed. The CTS cancel above signals the dial task; force a
                        // Hangup too so nothing can survive an "end" command.
                        BumpOutgoingCooldown("cancel in-flight", _cancelCooldown);
                        try { userAgent.Hangup(); } catch { /* ignore */ }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Hangup/cancel failed: {ex.Message}");
            }
            finally
            {
                if (!endedByReject)
                    EmitEndedOnce(lastNumber, attemptSnapshot);

                CleanupActiveSession();
            }
        }

        private async Task BlindTransfer(string numberOrUri, CancellationToken ct)
        {
            if (!_mqttOnline)
                throw new InvalidOperationException("MQTT is offline; SIP is disabled.");

            if (!IsCallSessionActive)
                throw new InvalidOperationException("No active call to transfer.");

            var uri = SIPURI.ParseSIPURI(NormaliseDestination(numberOrUri));

            // default timeout
            bool result = await userAgent.BlindTransfer(uri, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!result)
                throw new Exception($"Transfer to '{numberOrUri}' failed.");

            if (!_conferencePending)
            {
                EmitEvent(new VRPhoneEvent
                {
                    EventName = "transfer",
                    Number = numberOrUri
                });
            }
        }

        private async Task StartConference(string participantNumber, CancellationToken ct)
        {
            var confRoom = config.ConferenceRoom;
            var invitePrefix = string.IsNullOrWhiteSpace(config.ConferenceInviteExtension)
                ? "VRPH" : config.ConferenceInviteExtension;
            var dest = $"{invitePrefix}-{confRoom}-{participantNumber}";

            // Suppress ended/idle during the transfer+reconnect transition.
            _conferencePending = true;
            _conferenceRoomNumber = confRoom;

            // Tell VRC we're moving to a conference so it knows the new number.
            EmitEvent(new VRPhoneEvent
            {
                EventName = "conference",
                Number = confRoom
            });

            try
            {
                // Step 1: blind-transfer the active party into the conference room.
                // OnCallHungup will fire asynchronously; _conferencePending suppresses ended.
                await BlindTransfer(confRoom, ct).ConfigureAwait(false);

                // Step 2: let SIPSorcery finish processing the dialog teardown.
                await Task.Delay(1000, ct).ConfigureAwait(false);

                CleanupActiveSession();
                ct.ThrowIfCancellationRequested();

                // Clear flag now so any failure on the new leg emits ended normally.
                _conferencePending = false;
                _conferenceReconnecting = true;

                // Step 3: dial join+invite extension.
                // Asterisk puts us into the ConfBridge AND originates a call to participantNumber.
                if (debugMode) Console.WriteLine($"[CONF] Dialing join+invite extension: {dest}");

                _outgoingAttemptInFlight = true;
                StartOutgoingCallBackground(dest);
            }
            catch (Exception)
            {
                _conferencePending = false;
                _conferenceRoomNumber = null;
                // BlindTransfer may have failed before the remote sent BYE — hang up if dialog still alive.
                try { if (userAgent.IsCallActive) userAgent.Hangup(); } catch { }
                EmitEndedOnce(activeCallNumber, _activeOutgoingAttemptId);
                throw;
            }
        }

        private async Task SendDtmfDigits(string digits, CancellationToken ct)
        {
            if (!_mqttOnline)
                throw new InvalidOperationException("MQTT is offline; SIP is disabled.");

            if (!IsCallSessionActive)
                throw new InvalidOperationException("No active call to send DTMF on.");

            foreach (var ch in digits.Trim())
            {
                if (debugMode) Console.WriteLine($"Sending DTMF tone to call: '{ch}'");
                if (ct.IsCancellationRequested) break;

                if (!TrySymbolToDtmfTone(ch, out var tone))
                    continue; // skip unknown characters

                try
                {
                    await userAgent.SendDtmf(tone).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DTMF] Send failed, attempting recovery: {ex.Message}");
                    PrometheusMetricsNet.IncrementError();
                    ResetDtmfGenerator("send failure");
                }

                PrometheusMetricsNet.IncrementDtmfSent(ch.ToString());

                // optional pacing: some IVRs get cranky if you machine-gun digits
                await Task.Delay(120, ct).ConfigureAwait(false);
            }
        }

        private VoIPMediaSession CreateMediaSession(bool acceptRtpFromAny = false)
        {
            if (debugMode)
            {
                Console.WriteLine("----- Creating media session -----");
                Console.WriteLine($"Playback device: {AudioDeviceHelper.GetPlaybackName(_resolvedPlaybackIndex)} (index {_resolvedPlaybackIndex})");
                Console.WriteLine($"Recording device: {AudioDeviceHelper.GetRecordingName(_resolvedRecordingIndex)} (index {_resolvedRecordingIndex})");
            }

            // Create ONE audio endpoint per call and keep a handle so we can dispose it.
            var winAudio = new WindowsAudioEndPoint(
                audioEncoder,
                audioOutDeviceIndex: _resolvedPlaybackIndex,
                audioInDeviceIndex: _resolvedRecordingIndex
            );

            var bindAddr = IPAddress.Parse(config.SipLocalAddress);

            // Bind RTP sockets to the desired local interface so the SDP doesn't end up with 127.0.0.1.
            var session = new VoIPMediaSession(
                winAudio.ToMediaEndPoints(),
                bindAddress: bindAddr,
                bindPort: 0
            );

            session.AcceptRtpFromAny = acceptRtpFromAny;
            RtpStats.Attach(session);

            lock (sipLock)
            {
                activeAudioEndPoint = winAudio;
            }

            // Detect device-level audio failure (WaveIn/WaveOut error) so we know
            // the device vanished before the OS-level topology notification arrives.
            // The VoIPMediaSession stays alive (SIP signaling continues); only audio goes silent.
            winAudio.OnAudioSourceError += (errorMsg) =>
            {
                if (!_audioDeviceLost)
                {
                    _audioDeviceLost = true;
                    Console.WriteLine($"[AUDIO] Source error during call: {errorMsg}");
                    PrometheusMetricsNet.IncrementError();
                    PrometheusMetricsNet.IncrementAudioDeviceLost();
                    ReportAudioDevices(playbackOk: PhoneStatus.Playback.Available, recordingOk: false);

                    EmitAudioEvent("audio_lost");
                }
            };

            return session;
        }

        private void CleanupActiveSession()
        {
            lock (sipLock)
            {
                if (activeMediaSession != null)
                {
                    RtpStats.Detach();
                    try
                    {
                        activeMediaSession.Close("normal call end");
                    }
                    catch (Exception ex)
                    {
                        if (debugMode)
                            Console.WriteLine($"MediaSession close failed: {ex.Message}");
                    }

                    activeMediaSession = null;
                }

                if (activeAudioEndPoint != null)
                {
                    try
                    {
                        activeAudioEndPoint.CloseAudio();
                    }
                    catch (Exception ex)
                    {
                        if (debugMode)
                            Console.WriteLine($"AudioEndPoint close failed: {ex.Message}");
                    }

                    activeAudioEndPoint = null;
                }
            }
        }

        private string NormaliseDestination(string numberOrUri)
        {
            if (string.IsNullOrWhiteSpace(numberOrUri))
                return numberOrUri;

            if (numberOrUri.StartsWith("sip:", StringComparison.OrdinalIgnoreCase))
                return numberOrUri;

            if (numberOrUri.Contains('@', StringComparison.Ordinal))
                return "sip:" + numberOrUri; 

            var domain = !string.IsNullOrWhiteSpace(config.SipDomain) ? config.SipDomain
                : (!string.IsNullOrWhiteSpace(config.SipServer) ? config.SipServer : null);

            return domain != null ? $"sip:{numberOrUri}@{domain}" : numberOrUri;
        }

        private static string DtmfToneToSymbol(byte tone)
        {
            return tone switch
            {
                >= 0 and <= 9 => ((char)('0' + tone)).ToString(),
                10 => "*",
                11 => "#",
                12 => "A",
                13 => "B",
                14 => "C",
                15 => "D",
                _ => tone.ToString()
            };
        }

        private static bool TrySymbolToDtmfTone(char symbol, out byte tone)
        {
            tone = 0;
            if (symbol >= '0' && symbol <= '9')
            {
                tone = (byte)(symbol - '0');
                return true;
            }

            switch (symbol)
            {
                case '*': tone = 10; return true;
                case '#': tone = 11; return true;
                case 'A': case 'a': tone = 12; return true;
                case 'B': case 'b': tone = 13; return true;
                case 'C': case 'c': tone = 14; return true;
                case 'D': case 'd': tone = 15; return true;
                default: return false;
            }
        }

        // ---------------- MQTT publish helpers ----------------

        /// <summary>
        /// Maps internal state/event names to the numeric codes published on the wire
        /// (packed-int bits 0-3). Internal names stay long so console logs, the GUI,
        /// and Prometheus metrics remain readable. Unknown names map to -1 (not sent).
        /// The heartbeat reply is the bare "h" tag and has no code.
        /// </summary>
        private static int StateCode(string? state) => state switch
        {
            "idle"           => 0,
            "dialing"        => 1,
            "incoming"       => 2,
            "ringing"        => 3,
            "incall"         => 4,
            "busy"           => 5,
            "ended"          => 6,
            "dtmf"           => 7,
            "reset"          => 8,
            "sipmsg"         => 9,
            "transfer"       => 10,
            "conference"     => 11,
            "audio_lost"     => 12,
            "audio_restored" => 13,
            _ => -1
        };

        private async Task PublishStateUpdate(VRPhoneEvent ev)
        {
            // Tag wire format: "s<packed>,<caller>,<message>".
            // packed bits 0-3 = state code, 4-7 = flags (reserved), 8-19 = duration
            // seconds (reserved) — only the code is populated today. caller collapses
            // the old dn??n preference at the sender and must stay comma-free; message
            // is the last field and may contain anything.
            int code = StateCode(ev.EventName);
            if (code < 0)
            {
                if (debugMode)
                    Console.WriteLine($"[MQTT] Not publishing unknown state '{ev.EventName}'");
                return;
            }

            string caller = string.IsNullOrWhiteSpace(ev.DisplayName) ? (ev.Number ?? "") : ev.DisplayName!;
            string payload = "s" + code + "," + caller.Replace(',', ' ') + "," + (ev.Message ?? "");

            if (debugMode)
                Console.WriteLine($"[MQTT] Publishing state update: {payload}");

            await PublishText(stateTopic, payload).ConfigureAwait(false);
        }

        private async Task PublishAck(VRPhoneCMD cmd)
        {
            // No "ok" field: the ack topic itself implies success.
            var ack = new
            {
                c = cmd.Command,
                n = cmd.Number,
                d = cmd.Digits
            };

            await PublishJson(ackTopic, ack).ConfigureAwait(false);
            OnCommandAck?.Invoke(cmd.Command);
        }

        private async Task PublishError(string error, VRPhoneCMD? cmd = null)
        {
            // No "ok" field (the error topic implies failure) and no topic echo
            // (the prop already knows which topic it published to).
            var err = new
            {
                e = error,
                c = cmd?.Command,
                n = cmd?.Number,
                d = cmd?.Digits
            };

            await PublishJson(errorTopic, err).ConfigureAwait(false);
            OnCommandError?.Invoke(cmd?.Command ?? "unknown", error);
        }

        // Guards against a publish failure logging to the console, which would
        // re-enter PublishLog and loop forever. Per-thread so concurrent log lines
        // from different threads are unaffected.
        [ThreadStatic] private static bool _inPublishLog;

        /// <summary>
        /// Mirrors a single console/log line to the MQTT logs topic.
        /// Fire-and-forget; never throws and never logs (to avoid feedback loops).
        /// </summary>
        public void PublishLog(string line)
        {
            if (!config.LogsToMqtt) return;
            if (string.IsNullOrEmpty(line)) return;
            if (_inPublishLog) return;            // we're being called from our own failure path
            if (!mqttClient.IsConnected) return;

            _inPublishLog = true;
            try
            {
                var payload = Encoding.UTF8.GetBytes(line);
                var msg = new MqttApplicationMessageBuilder()
                    .WithTopic(logsTopic)
                    .WithPayload(payload)
                    .Build();

                // Fire-and-forget: don't block the console writer; swallow all errors.
                _ = mqttClient.PublishAsync(msg).ContinueWith(
                    t => { _ = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted);
            }
            catch { /* never let logging break the app */ }
            finally
            {
                _inPublishLog = false;
            }
        }

        // Milliseconds before the first order and between the two. Right after a join the world may still
        // load the player; an order to a phone that sits changes nothing.
        private static readonly int[] _autoSeatDelays = { 3000, 12000 };
        private CancellationTokenSource? _autoSeat;

        /// <summary>
        /// Seats a phone that just connected, if the settings ask for it. A phone that stands up
        /// later is left alone until it connects again.
        /// </summary>
        private void ScheduleAutoSeat()
        {
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _autoSeat, cts)?.Cancel();
            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (int delay in _autoSeatDelays)
                    {
                        await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                        if (config.AutoSeatPhone && HasMatchedPhone && _mqttOnline)
                            await SeatPhone().ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { /* connected again, or shutting down */ }
            });
        }

        /// <summary>
        /// Orders the ingame phone's player into the phone's station. The world has no answer to it.
        /// </summary>
        public async Task SeatPhone()
        {
            Console.WriteLine("Seating the ingame phone.");
            await PublishText(stateTopic, "t1").ConfigureAwait(false);
        }

        /// <summary>
        /// Publishes a pre-built tag-format payload verbatim (state topic wire format).
        /// Ack/error/dtmf topics keep JSON via <see cref="PublishJson"/>.
        /// </summary>
        private async Task PublishText(string topic, string payload)
        {
            if (!mqttClient.IsConnected) return;

            try
            {
                var msg = new MqttApplicationMessageBuilder()
                    .WithTopic(topic)
                    .WithPayload(Encoding.UTF8.GetBytes(payload))
                    .Build();

                await mqttClient.PublishAsync(msg).ConfigureAwait(false);
                PrometheusMetricsNet.IncrementMqttMessagesPublished();
            }
            catch (Exception ex)
            {
                PrometheusMetricsNet.IncrementError();

                if (debugMode)
                    Console.WriteLine($"MQTT publish failed (topic='{topic}'): {ex.Message}");
            }
        }

        private async Task PublishJson(string topic, object obj, bool retain = false)
        {
            if (!mqttClient.IsConnected) return;

            try
            {
                var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, JsonNoNullOptions));
                var msg = new MqttApplicationMessageBuilder()
                    .WithTopic(topic)
                    .WithPayload(payload)
                    .WithRetainFlag(retain)
                    .Build();

                await mqttClient.PublishAsync(msg).ConfigureAwait(false);
                PrometheusMetricsNet.IncrementMqttMessagesPublished();
            }
            catch (Exception ex)
            {
                PrometheusMetricsNet.IncrementError();

                if (debugMode)
                    Console.WriteLine($"MQTT publish failed (topic='{topic}'): {ex.Message}");
            }
        }

        // ---------------- AUDIO DEVICE RESILIENCE ----------------

        /// <summary>
        /// Reacts to OS-level audio device add/remove/state changes (debounced by AudioDeviceMonitor).
        /// Two transitions matter:
        ///   available → unavailable  (device lost)
        ///   unavailable → available  (device recovered — attempt restart)
        /// </summary>
        private void HandleAudioDeviceTopologyChange()
        {
            bool playbackOk = AudioDeviceMonitor.IsPlaybackDeviceAvailable(_resolvedPlaybackIndex);
            bool recordingOk = AudioDeviceMonitor.IsRecordingDeviceAvailable(_resolvedRecordingIndex);
            bool devicesOk = playbackOk && recordingOk;
            ReportAudioDevices(playbackOk, recordingOk);

            if (!devicesOk && !_audioDeviceLost)
            {
                // ---- Device just disappeared ----
                _audioDeviceLost = true;
                Console.WriteLine($"[AUDIO] Device lost! Playback={playbackOk} Recording={recordingOk}");
                PrometheusMetricsNet.IncrementAudioDeviceLost();

                EmitAudioEvent("audio_lost");
            }
            else if (devicesOk && _audioDeviceLost)
            {
                // ---- Device came back ----
                _audioDeviceLost = false;
                Console.WriteLine("[AUDIO] Device recovered. Attempting audio restart...");
                PrometheusMetricsNet.IncrementAudioDeviceRestored();

                AttemptFullAudioRecovery();

                EmitAudioEvent("audio_restored");
            }
        }

        /// <summary>
        /// Publishes which devices are in use. A configured device that does not exist counts as not
        /// available: the Windows default stands in for it, which is rarely the one VRChat uses.
        /// </summary>
        private void ReportAudioDevices(bool playbackOk, bool recordingOk)
        {
            static PhoneStatus.AudioDevice Describe(string? configured, int index, string name, bool available)
            {
                bool wantsDefault = AudioDeviceHelper.IsDefault(configured);
                return new(name, wantsDefault ? "" : configured!, wantsDefault || index >= 0, available);
            }
            PhoneStatus.Playback = Describe(config.AudioPlaybackDevice, _resolvedPlaybackIndex,
                AudioDeviceHelper.GetPlaybackName(_resolvedPlaybackIndex), playbackOk);
            PhoneStatus.Recording = Describe(config.AudioRecordingDevice, _resolvedRecordingIndex,
                AudioDeviceHelper.GetRecordingName(_resolvedRecordingIndex), recordingOk);
            PrometheusMetricsNet.SetAudioDeviceAvailable(
                playbackOk && recordingOk && PhoneStatus.Playback.Found && PhoneStatus.Recording.Found);
        }

        /// <summary>
        /// Best-effort recovery of every audio component after a device reappears.
        /// </summary>
        private void AttemptFullAudioRecovery()
        {
            // 1. DTMF generator — flush buffer and release device so it reopens on next use
            ResetDtmfGenerator("device recovered");

            // 2. SoundPlayer — stop any active loop and re-start it on the reopened device
            try
            {
                var loopKind = _currentLoop;  // snapshot volatile before stop

                soundPlayer.StopAll();

                if (!string.IsNullOrWhiteSpace(loopKind))
                {
                    var file = loopKind switch
                    {
                        "incoming" => config.RingtoneFile,
                        "ringing"  => config.RingingFile,
                        _          => null
                    };

                    if (!string.IsNullOrWhiteSpace(file))
                    {
                        soundPlayer.StartLoop(file, config.SoundVolume);
                        if (debugMode) Console.WriteLine($"[AUDIO] Re-started '{loopKind}' loop after recovery.");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AUDIO] SoundPlayer recovery failed: {ex.Message}");
                PrometheusMetricsNet.IncrementError();
            }

            // 3. Active call audio — restart the WindowsAudioEndPoint in-place
            AttemptCallAudioRecovery();
        }

        /// <summary>
        /// Restarts the active call's WindowsAudioEndPoint without tearing down the SIP dialog.
        ///
        /// How this works:
        ///   • VoIPMediaSession subscribes to events on the WindowsAudioEndPoint *object*.
        ///   • CloseAudio() disposes the internal WaveIn/WaveOut.
        ///   • StartAudio() creates fresh WaveIn/WaveOut on the same device index.
        ///   • The session's event wiring remains attached to the same object →
        ///     RTP audio flows again automatically once StartAudio() succeeds.
        /// </summary>
        private void AttemptCallAudioRecovery()
        {
            lock (sipLock)
            {
                if (activeAudioEndPoint == null)
                    return;

                if (!userAgent.IsCallActive)
                {
                    if (debugMode) Console.WriteLine("[AUDIO] No active call; skipping call audio recovery.");
                    return;
                }

                try
                {
                    Console.WriteLine("[AUDIO] Restarting call audio endpoint...");

                    // Tear down the dead WaveIn/WaveOut
                    activeAudioEndPoint.CloseAudio().Wait(2000);

                    // Recreate them on the (now-available) device.
                    // The session still holds event subscriptions on this same object,
                    // so audio starts flowing again without any re-INVITE.
                    activeAudioEndPoint.StartAudio().Wait(2000);

                    Console.WriteLine("[AUDIO] Call audio endpoint restarted successfully.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AUDIO] Call audio restart failed: {ex.Message}");
                    Console.WriteLine("[AUDIO] Call signaling is still alive; audio will resume if device becomes available.");
                    PrometheusMetricsNet.IncrementError();
                }
            }
        }

        /// <summary>
        /// Publishes an audio-specific event to the MQTT state topic.
        /// Bypasses the call state machine (Prometheus gauge / Calls dictionary) because
        /// audio events are orthogonal to call state — a call stays "incall" even when
        /// audio is temporarily lost.
        /// </summary>
        private void EmitAudioEvent(string eventName)
        {
            Console.WriteLine($"[AUDIO] Event: {eventName}");

            _ = PublishStateUpdate(new VRPhoneEvent
            {
                EventName = eventName,
                Number = activeCallNumber ?? "_"
            });
        }
    }

    class VRPhoneEvent
    {
        public string Number { get; set; }
        public string? Digits { get; set; }
        public string? DisplayName { get; set; }
        public string? EventName { get; set; }
        public string? Message { get; set; }
    }

    class VRPhoneCMD
    {
        public string Command { get; set; }
        public string Number { get; set; }
        public string Digits { get; set; }

        /// <summary>
        /// Parses the tag command wire format: single-char tag + optional argument.
        /// h=heartbeat, R=reset, a=answer, e=end, c&lt;number&gt;=call, d&lt;digits&gt;=dtmf,
        /// f&lt;number&gt;=startconference, x&lt;number&gt;=transfer. Internal command names
        /// stay long so Execute, acks, errors, and the GUI remain readable.
        /// Returns null for an unknown tag.
        /// </summary>
        public static VRPhoneCMD? FromTag(string payload)
        {
            // Bare tags must be exactly one char — "hello" must not pass as a heartbeat
            // and "end test" must not hang up a call (the old JSON parser rejected both).
            bool bare = payload.Length == 1;
            string arg = bare ? "" : payload[1..];
            return payload[0] switch
            {
                'h' when bare => new VRPhoneCMD { Command = "heartbeat" },
                'R' when bare => new VRPhoneCMD { Command = "reset" },
                'a' when bare => new VRPhoneCMD { Command = "answer" },
                'e' when bare => new VRPhoneCMD { Command = "end" },
                'c' => new VRPhoneCMD { Command = "call", Number = arg },
                'd' => new VRPhoneCMD { Command = "dtmf", Digits = arg },
                'f' => new VRPhoneCMD { Command = "startconference", Number = arg },
                'x' => new VRPhoneCMD { Command = "transfer", Number = arg },
                _ => null
            };
        }
    }

    class VRPhoneState
    {
        public string Number { get; set; }
        public string Digits { get; set; }
        public string DisplayName { get; set; }
        public string State { get; set; }
        public string Message { get; set; }

        public static VRPhoneState FromEvent(VRPhoneEvent ev, string key)
        {
            return new VRPhoneState
            {
                Number = ev.Number,
                Digits = ev.Digits,
                DisplayName = ev.DisplayName,
                State = ev.EventName,
                Message = ev.Message
            };
        }

        public VRPhoneState Merge(VRPhoneEvent ev)
        {
            State = ev.EventName;
            Number = ev.Number;
            if (!string.IsNullOrWhiteSpace(ev.Digits)) Digits = ev.Digits;
            if (!string.IsNullOrWhiteSpace(ev.DisplayName)) DisplayName = ev.DisplayName;
            if (!string.IsNullOrWhiteSpace(ev.Message)) Message = ev.Message;

            return this;
        }

        public VRPhoneState Apply(VRPhoneEvent ev)
        {
            return Merge(ev);
        }
    }

    class DiscoveredPhone
    {
        /// <summary>
        /// UUID extracted from the discovery topic path (e.g., MD5 hash of player name).
        /// Not part of the JSON payload.
        /// </summary>
        [JsonIgnore]
        public string? Uuid { get; set; }

        public string? StateTopic { get; set; }
        public string? CommandTopic { get; set; }
        public string? ActivePlayer { get; set; }

        [JsonIgnore]
        public DateTime LastSeen { get; set; }

        /// <summary>
        /// Parses the tag discovery wire format: "p&lt;stateTopic&gt;,&lt;commandTopic&gt;,&lt;playerName&gt;".
        /// The player name is the last field and unrestricted. Returns null when malformed.
        /// </summary>
        public static DiscoveredPhone? FromTag(string payload)
        {
            if (payload.Length < 2 || payload[0] != 'p') return null;

            var rest = payload[1..];
            int firstComma = rest.IndexOf(',');
            if (firstComma < 0) return null;
            int secondComma = rest.IndexOf(',', firstComma + 1);
            if (secondComma < 0) return null;

            return new DiscoveredPhone
            {
                StateTopic   = rest[..firstComma],
                CommandTopic = rest[(firstComma + 1)..secondComma],
                ActivePlayer = rest[(secondComma + 1)..]
            };
        }
    }
}
