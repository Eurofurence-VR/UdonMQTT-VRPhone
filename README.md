# UdonMQTT-VRPhone

UdonMQTT-VRPhone is a SIP–MQTT telephony bridge for VRChat. It connects an in-world Udon phone prop — running on top of the UdonMQTT transport layer — to a real VoIP/SIP call, so that voice calls placed from inside VRChat are routed to and from an actual PBX or SIP softphone.

The MQTT bridge used by the in-world prop is available at [UdonMQTT](https://github.com/eurofurence/UdonMQTT-Bridge).

---

## Overview

The in-world UdonSharp behaviour publishes and subscribes to MQTT topics to control a virtual phone prop. VRPhone Controller runs on the desktop alongside VRChat and acts as the far end of that MQTT channel. When the in-world prop signals an outgoing call, the controller places a real SIP call; when audio arrives from the SIP leg, it is played back through a configurable Windows audio device, and microphone audio is captured and sent the other way.

The application provides:

- **SIP client** — full registration, outgoing/incoming call handling, DTMF, and TLS signalling
- **MQTT client** — command/control channel to the Udon world prop
- **Audio I/O** — full-duplex playback and recording via WASAPI with configurable device selection and notification sounds
- **Phone discovery** — MQTT-based detection of in-world phone UUIDs so the controller can route to the right prop
- **One-click start/stop** with a live status indicator
- **Live status dashboard** showing connection states and call statistics
- **Settings editor** for all configuration options (no manual JSON editing)
- **Persistent console log** with timestamps, auto-scroll, and log rotation
- **Prometheus metrics** endpoint for real-time observability

---

## Requirements

- Windows 10/11
- [.NET 8.0 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (Desktop)
- An accessible MQTT broker (same one used by your UdonMQTT world)
- A SIP server or PBX (e.g. FreePBX, Asterisk, a hosted VoIP provider)

---

## Getting Started

1. Download the latest release and run `UdonMQTT-VRPhone.exe`.
2. Open the **Settings** tab and configure your MQTT broker, SIP server credentials, and audio devices.
3. Click **Save**, then switch to the **Status** tab and click **Start**.
4. Enter the VRChat world containing the UdonMQTT phone prop. The controller discovers the in-world phone automatically over MQTT.
5. Status cards update every 2 seconds. Console output appears in the log panel below.

Configuration is stored at `%LOCALAPPDATA%\VRPhoneCTRL\mqtt_config.json` and is created automatically with defaults on first run.

---

## Features

### Status Tab

The status tab shows the live state of the VRPhone service after it is started.

**Connection status cards:**

| Card | Description |
|---|---|
| MQTT Broker | Whether the MQTT client is connected to the broker |
| SIP Server | Whether the SIP client is registered with the PBX |
| Audio Device | Whether the configured audio device is available |
| Call | Whether a call is currently active |
| Call State | Current call state (Idle, Dialing, Ringing, In Call, Ended) |
| Uptime | Service uptime in HH:MM:SS |

**Counter cards:** Calls Started, Calls Ended, SIP Invites In, SIP Invites Out, DTMF Sent, DTMF Received, MQTT Published, MQTT Received, Errors, Audio Device Lost, MQTT Reconnects, Last Call Duration.

**Last calls:** the 20 most recent call attempts, newest first — time, direction (`in`/`out`), number, outcome and talk time. Outcomes are `answered` (green), `ringing` (amber, still in progress) and, in red, the ways a call never connected: `missed`, `no-answer`, `busy`, `no-phone` (rejected 480 because no ingame phone was matched — see `RequireDiscoveredPhone`), `offline` (rejected 503 because MQTT was down) and `rejected` (self-call). Attempts the PBX was turned away on are listed too, so a phone nobody can reach still shows who tried. The list body is a fixed 12 rows tall and scrolls beyond that, so a busy phone cannot push the console log down the tab. The list lives in memory only and is not persisted across restarts; a display name sent by the PBX appears as the row tooltip.

Metrics are fetched from the Prometheus endpoint exposed by the VRPhone service (configurable host/port). A banner is shown when metrics are unavailable. The **Refresh** button forces an immediate update. The last-calls list is read in-process, so it stays live even when the metrics endpoint is not reachable.

**Console log:** Timestamped output from the VRPhone service, capped at 500 lines. Auto-scroll can be toggled. Logs are saved to `%LOCALAPPDATA%\VRPhoneCTRL\VRPhoneCTRL_*.log` with rotation (max 5 files).

### Settings Tab

All settings are edited in-app. Changes are not applied until **Save** is clicked. Unsaved changes are indicated in the status bar.

While the service is running, **Save** applies hot-reloadable settings immediately: sound files (ringing, ringtone, hangup), volume, debug mode, log mirroring, SIP display name, conference settings, and the phonebook. A ringtone or ringback loop that is currently playing picks up a changed file or volume on the spot. All other settings (MQTT connection, topics, player name, SIP connection, audio devices, HTTP endpoints) stay pending: the status bar lists them and offers a **Restart Service** button - the service restarts in-app, the application does not need to be closed.

| Group | Settings |
|---|---|
| **MQTT** | Broker address, port, username, password, TLS toggle, allow untrusted certs, ignore cert errors, base topic, player name, auto-start on launch |
| **SIP** | SIP server, port, domain, display name, username, password, TLS toggle, local bind address, local port |
| **Audio** | Playback device, recording device, ringing sound file, ringtone file, hangup sound file, volume |
| **Monitoring** | Prometheus host, Prometheus port |
| **Debug** | Debug mode toggle |

**Reset Defaults** restores all fields to built-in defaults without saving. **Reload** discards unsaved edits and reloads from disk.

---

## Topics and Phone Discovery

All signalling topics are derived at startup from the configured base topic and the md5 hash of `PlayerName` (`{base}/command/{md5}`, `{base}/state/{md5}`, and so on) - the same hash the in-world prop computes from the local display name. `PlayerName` must therefore exactly match the in-game display name, including case.

Discovery is presence-only: the in-world prop periodically announces itself on `{base}/discovery/{md5}`, which the controller uses to match the active phone, gate SIP registration (`RequireDiscoveredPhone`), and expire dead props via a 120-second watchdog. If a matched prop announces topics that differ from the computed ones (a `PlayerName` mismatch), the controller logs a warning instead of switching - fix the config rather than relying on discovery.

---

## Audio

VRPhone uses WASAPI (via NAudio) for low-latency full-duplex audio. Devices are selected by name in the Settings tab; leaving either field blank selects the Windows default device.

Three optional notification sounds can be configured:

| Sound | Trigger | Playback |
|---|---|---|
| Ringing file | Outgoing call is ringing (180 response) | Loops until answered or cancelled |
| Ringtone file | Incoming call is waiting to be answered | Loops until answered or rejected |
| Hangup file | Call ends | One-shot |

Volume applies to all three sounds (0.0–1.0, default 0.8). WAV and MP3 formats are supported.

---

## Call Behaviour

- **Outgoing call timeout:** 25 seconds — the call is cancelled if unanswered
- **Incoming call:** automatically surfaced to the in-world prop for the user to accept or reject
- **Anti-spam cooldowns:** 3-second minimum between outgoing calls; 3-second minimum before hangup is allowed; 500 ms cancel delay with 1-second cooldown — prevents accidental disconnects and rapid-fire call attempts
- **DTMF:** both in-band (audio tones) and out-of-band (SIP INFO) are supported

---

## Monitoring

VRPhone exposes Prometheus metrics at `http://127.0.0.1:9185/metrics` (configurable via `PrometheusMetricsHost` and `PrometheusMetricsPort`).

Key metrics: MQTT connection state and message counters, SIP registration state, audio device availability, call state gauges, DTMF sent/received counts, call duration, error counts, and process uptime.

---

## Configuration Reference

Defaults written on first run:

| Setting | Default | Description |
|---|---|---|
| `BrokerAddress` | `localhost` | MQTT broker hostname |
| `Port` | `1883` | MQTT broker port |
| `Username` | `vrphone` | Broker username |
| `Password` | `vrphone` | Broker password |
| `UseTLS` | `false` | Enable TLS for MQTT |
| `AllowUntrustedCert` | `false` | Accept untrusted certificates |
| `IgnoreCertErrors` | `false` | Ignore all certificate errors |
| `IngameBaseTopic` | `udonmqtt/vrphone` | Base MQTT topic prefix |
| `PlayerName` | `VR Phone` | In-game display name; its md5 hash forms the signalling topics (case-sensitive) |
| `SipServer` | `localhost` | SIP PBX hostname or IP |
| `SipPort` | `5060` | SIP port (5060 UDP/TCP, 5061 TLS) |
| `SipDomain` | `localhost` | SIP domain / realm |
| `SipDisplayName` | `VRPhone` | Caller ID name shown to the remote party |
| `SipUsername` | _(empty)_ | SIP extension or account name |
| `SipPassword` | _(empty)_ | SIP account password |
| `SipUseTls` | `false` | Enable TLS for SIP signalling |
| `SipLocalAddress` | `0.0.0.0` | Local IP for SIP socket binding (`0.0.0.0` = all interfaces) |
| `SipLocalPort` | `0` | Local SIP listen port (`0` = OS-chosen) |
| `AudioPlaybackDevice` | _(empty)_ | Playback device name (empty = Windows default) |
| `AudioRecordingDevice` | _(empty)_ | Recording device name (empty = Windows default) |
| `RingingFile` | _(empty)_ | Sound file played while outgoing call rings (loops) |
| `RingtoneFile` | _(empty)_ | Sound file played for incoming calls (loops) |
| `HangupFile` | _(empty)_ | Sound file played when call ends (one-shot) |
| `SoundVolume` | `0.8` | Notification sound volume (0.0–1.0) |
| `PrometheusMetricsHost` | `127.0.0.1` | Metrics bind address |
| `PrometheusMetricsPort` | `9185` | Metrics port |
| `DebugMode` | `false` | Enable verbose debug output |
| `AutoStartOnLaunch` | `false` | Start service automatically on app launch |

---

## Building from Source

```bash
git clone https://github.com/eurofurence/UdonMQTT-VRPhone
cd UdonMQTT-VRPhone
dotnet build
```

Requires the [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The project targets `net8.0-windows` (WPF).

To produce a self-contained executable:

```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

---

## Project Structure

```
UdonMQTT-VRPhone/
├── Core/               # VRPhone engine (SIP, MQTT, audio, phone discovery, Prometheus)
├── Services/           # Service lifecycle, config I/O, metrics fetching, console capture
├── ViewModels/         # MVVM view models (MainViewModel, SettingsViewModel, StatusViewModel)
├── Converters/         # WPF value converters (bool → color/visibility, call state → color, uptime)
├── MainWindow.xaml     # Two-tab UI (Status + Settings)
└── App.xaml            # Application entry point and theme resources
```

---

## License

See [LICENSE](LICENSE) for details.
