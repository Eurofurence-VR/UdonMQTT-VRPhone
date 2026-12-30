# UdonMQTT-VRPhone

UdonMQTT-VRPhone is a SIP–MQTT telephony bridge for VRChat. It connects an in-world Udon phone prop — running on top of the UdonMQTT transport layer — to a real VoIP/SIP call, so that voice calls placed from inside VRChat are routed to and from an actual PBX or SIP softphone.

The MQTT bridge used by the in-world prop is available at [UdonMQTT](https://github.com/Eurofurence-VR/UdonMQTT-Bridge).

![VRPhone Controller Status tab during a call](docs/images/vrphone-status.png)

---

## Overview

The in-world UdonSharp behaviour publishes and subscribes to MQTT topics to control a virtual phone prop. VRPhone Controller runs on the desktop alongside VRChat and acts as the far end of that MQTT channel. When the in-world prop signals an outgoing call, the controller places a real SIP call; when audio arrives from the SIP leg, it is played back through a configurable Windows audio device, and microphone audio is captured and sent the other way.

The application provides:

- **SIP client** — full registration, outgoing/incoming call handling and DTMF, over UDP
- **MQTT client** — command/control channel to the Udon world prop
- **Audio I/O** — full-duplex playback and recording via WASAPI with configurable device selection and notification sounds
- **Phone discovery** — MQTT-based detection of in-world phone UUIDs so the controller can route to the right prop
- **One-click start/stop** with a live status indicator
- **Live status dashboard** with connection states and their reasons, the running call, audio levels and call statistics
- **Tray icon** that shows the ingame phone and calls
- **Settings editor** for all configuration options (no manual JSON editing)
- **Persistent console log** with timestamps, auto-scroll, and log rotation
- **Prometheus metrics** endpoint for real-time observability
- **Update check** that reports a new version on GitHub (can be turned off)

---

## Requirements

- Windows 10/11
- [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (Desktop)
- An accessible MQTT broker (same one used by your UdonMQTT world)
- A SIP server or PBX (e.g. FreePBX, Asterisk, a hosted VoIP provider)

---

## Getting Started

1. Download the latest release and install it:
   - `UdonMQTT-VRPhone-<version>-Setup.exe` installs for the current user, without administrator rights, and updates an existing installation. `/S` installs silently, `/D=<folder>` (last argument, no quotes) sets the folder.
   - `UdonMQTT-VRPhone-<version>-win-x64.zip` is the portable version: unpack the `UdonMQTT-VRPhone` folder anywhere and run `UdonMQTT-VRPhone.exe` in it.
2. Open the **Settings** tab and configure your MQTT broker, SIP server credentials, and audio devices.
3. Click **Save**, then switch to the **Status** tab and click **Start**.
4. Enter the VRChat world containing the UdonMQTT phone prop. The controller discovers the in-world phone automatically over MQTT.
5. The status updates every 2 seconds, the running call at once. Console output appears in the log panel below.

Configuration is stored at `%LOCALAPPDATA%\VRPhoneCTRL\mqtt_config.json` and is created automatically with defaults on first run. Updates keep it; the uninstaller deletes it, with the logs, only when you tick that option.

---

## Features

### Status Tab

The status tab shows the live state of the VRPhone service after it is started.

**Connection status:**

| Field | Description |
|---|---|
| MQTT Broker | Whether the MQTT client is connected to the broker |
| SIP Server | Registration with the PBX, with the reason when there is none: waiting for the ingame phone (`RequireDiscoveredPhone`), no answer from the server, refused |
| Ingame Phone | Whether the phone of this player announces itself, and when it did last. "Unreachable" means `PlayerName` does not match the display name exactly |
| Playback, Recording | The audio devices in use. Red when a configured device does not exist and the Windows default stands in for it, or when the device disappeared. The devices are chosen when the service starts, so restart it after plugging a missing one in |
| Phonebook | Whether the phonebook server runs, and when VRChat last downloaded the phonebook |

**Seat Phone** puts the player of the ingame phone into the phone's seat in the world, for example after the client joined again. It is available while the ingame phone is connected and needs a world whose phone has a seat (VR Phone World Edition 3.4 or newer). The world does not report back whether the player sits. With **Seat the ingame phone when it connects** (`AutoSeatPhone`) in the settings the app does it by itself each time the phone's client joins the world; a phone that is stood up later stays up until it joins again.

**Call:** who the phone is talking to, the talk time, and the voice packets received, lost and sent. "No voice from the other side" appears when a call has been up for 3 seconds without voice packets arriving. The level meters show both audio devices: **From VRChat** is what the caller hears, **To VRChat** what VRChat hears. Red means the voice is distorted.

**Statistics:** calls answered, missed, not answered (outgoing) and rejected (busy, no ingame phone, MQTT offline, own number), SIP invites in and out, duration of the last call, uptime, keypad tones (DTMF), lost audio devices, failed SIP registrations, MQTT messages and connection changes, and errors.

**Last calls:** the 20 most recent call attempts, newest first — time, direction (`in`/`out`), number, outcome and talk time. Outcomes are `answered` (green), `ringing` (blue, still in progress) and, in red, the ways a call never connected: `missed`, `no-answer`, `busy`, `no-phone` (rejected 480 because no ingame phone was matched — see `RequireDiscoveredPhone`), `offline` (rejected 503 because MQTT was down) and `rejected` (self-call). Attempts the PBX was turned away on are listed too, so a phone nobody can reach still shows who tried. The list body is a fixed 12 rows tall and scrolls beyond that, so a busy phone cannot push the console log down the tab. The list lives in memory only and is not persisted across restarts; a display name sent by the PBX appears as the row tooltip.

The status reads its values in-process, so a metrics-port conflict cannot blank it. The **Refresh Now** button forces an immediate update.

**Console log:** Timestamped output from the VRPhone service with severity coloring, a text filter, Copy and Open-Log-Folder buttons, capped at 500 lines. Auto-scroll can be toggled. Logs are saved to `%LOCALAPPDATA%\VRPhoneCTRL\VRPhoneCTRL_*.log` with rotation (max 5 files).

### Tray Icon

A telephone appears in the notification area while the ingame phone is connected. A hand reaches for it while it rings, and the handset is off during a call. Pointing at it shows the registration and the call. Double-click opens the window; right-click offers **Open** and **Stop**.

### Settings Tab

All settings are edited in-app. Changes are not applied until **Save** is clicked. The number of unsaved changes is shown next to the buttons.

While the service is running, **Save** applies hot-reloadable settings immediately: sound files (ringing, ringtone, hangup), volume, debug mode, log mirroring, automatic seating, SIP display name, conference settings, and the phonebook. A ringtone or ringback loop that is currently playing picks up a changed file or volume on the spot. All other settings (MQTT connection, topics, player name, SIP connection, audio devices, HTTP endpoints) stay pending: the status bar lists them and offers a **Restart Service** button - the service restarts in-app, the application does not need to be closed.

| Group | Settings |
|---|---|
| **MQTT** | Broker address, port, username, password, TLS toggle, allow untrusted certs, ignore cert errors, base topic, player name, debug mode, auto-start on launch, log mirroring to MQTT, require a matched ingame phone, seat the ingame phone when it connects |
| **SIP** | SIP server, domain, username, password, display name, local bind address, local port |
| **Audio** | Playback device (to VRChat), recording device (from VRChat), ringing sound file, ringtone file, hangup sound file, volume |
| **Monitoring** | Metrics host, metrics port |
| **Conference** | Enable, conference room, invite extension |
| **Phonebook** | HTTP host, HTTP port of the phonebook server |
| **Updates** | Daily update check, **Check Now** button |

![VRPhone Controller Settings tab](docs/images/vrphone-settings.png)

**Reset Defaults** restores all fields to built-in defaults without saving. **Reload from Disk** discards unsaved edits and reloads from disk.

### Updates

The app asks GitHub for its latest release when it starts and once a day after that. When there is a newer version, the top of the window shows it with a **Download...** button that opens the release page. Nothing is downloaded or installed by itself: stop the service, close the window and run the new installer or unpack the new ZIP.

To turn the check off, clear **Check for updates every day** in the settings and click **Save**, or start the app with `--check-for-updates false`. **Check Now** works in both cases. The request goes to `api.github.com` and carries nothing but the name and version of the app.

---

## Topics and Phone Discovery

All signalling topics are derived at startup from the configured base topic and the md5 hash of `PlayerName` (`{base}/command/{md5}`, `{base}/state/{md5}`, and so on) - the same hash the in-world prop computes from the local display name. `PlayerName` must therefore exactly match the in-game display name, including case.

Discovery is presence-only: the in-world prop periodically announces itself on `{base}/discovery/{md5}`, which the controller uses to match the active phone, gate SIP registration (`RequireDiscoveredPhone`), and expire dead props via a 120-second watchdog. If a matched prop announces topics that differ from the computed ones (a `PlayerName` mismatch), the controller logs a warning instead of switching - fix the config rather than relying on discovery.

---

## Audio

VRPhone uses WASAPI (via NAudio) for low-latency full-duplex audio. Devices are selected by name in the Settings tab; leaving either on `(default)` selects the Windows default device.

| Device | Direction | With a virtual cable |
|---|---|---|
| Playback | **To VRChat**: what VRChat hears (caller, ring sounds, keypad tones) | VRChat uses the other end of the cable as its microphone |
| Recording | **From VRChat**: what the caller hears | VRChat plays its sound into the other end of the cable |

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

| Metric | Meaning |
|---|---|
| `vrphone_mqtt_connected`, `vrphone_mqtt_messages_published_total`, `vrphone_mqtt_messages_received_total`, `vrphone_mqtt_connection_changes_total` | MQTT connection |
| `vrphone_sip_registered`, `vrphone_sip_register_success_total`, `vrphone_sip_register_failed_total` | Registration with the PBX. A PBX that does not answer counts as not registered |
| `vrphone_ingame_phone_connected`, `vrphone_ingame_phone_last_seen_timestamp_seconds` | The phone in the world |
| `vrphone_call_active`, `vrphone_call_state{state}`, `vrphone_calls_started_total`, `vrphone_calls_ended_total`, `vrphone_last_call_duration_seconds` | Calls |
| `vrphone_call_results_total{result}` | Finished call attempts: `answered`, `missed`, `noanswer`, `busy`, `nophone`, `offline`, `rejected` |
| `vrphone_sip_invite_in_total`, `vrphone_sip_invite_out_total`, `vrphone_sip_invite_rejected_busy_total`, `vrphone_sip_invite_rejected_no_phone_total` | SIP invites |
| `vrphone_rtp_packets_received_total`, `vrphone_rtp_packets_lost_total`, `vrphone_rtp_packets_sent_total` | Voice packets |
| `vrphone_audio_device_available`, `vrphone_audio_device_lost_total`, `vrphone_audio_device_restored_total` | Audio devices. 0 also when a configured device does not exist |
| `vrphone_phonebook_server_running`, `vrphone_phonebook_requests_total`, `vrphone_phonebook_last_request_timestamp_seconds` | Phonebook server |
| `vrphone_dtmf_sent_total{digit}`, `vrphone_dtmf_received_total{digit}` | Keypad tones |
| `vrphone_errors_total`, `vrphone_process_uptime_seconds`, `vrphone_build_info{version}` | Process |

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
| `AutoSeatPhone` | `false` | Seat the ingame phone each time its client joins the world |
| `SipServer` | `localhost` | SIP PBX hostname or IP. A port other than 5060 goes behind it (`pbx.local:5070`), here and in `SipDomain` |
| `SipDomain` | `localhost` | SIP domain / realm |
| `SipDisplayName` | `VRPhone` | Caller ID name shown to the remote party |
| `SipUsername` | _(empty)_ | SIP extension or account name |
| `SipPassword` | _(empty)_ | SIP account password |
| `SipLocalAddress` | `0.0.0.0` | Local IP for SIP socket binding (`0.0.0.0` = all interfaces) |
| `SipLocalPort` | `0` | Local SIP listen port (`0` = OS-chosen) |
| `AudioPlaybackDevice` | _(empty)_ | Playback device name, to VRChat (empty = Windows default) |
| `AudioRecordingDevice` | _(empty)_ | Recording device name, from VRChat (empty = Windows default) |
| `RingingFile` | _(empty)_ | Sound file played while outgoing call rings (loops) |
| `RingtoneFile` | _(empty)_ | Sound file played for incoming calls (loops) |
| `HangupFile` | _(empty)_ | Sound file played when call ends (one-shot) |
| `SoundVolume` | `0.8` | Notification sound volume (0.0–1.0) |
| `PrometheusMetricsHost` | `127.0.0.1` | Metrics bind address |
| `PrometheusMetricsPort` | `9185` | Metrics port |
| `DebugMode` | `false` | Enable verbose debug output |
| `AutoStartOnLaunch` | `false` | Start service automatically on app launch |
| `CheckForUpdates` | `true` | Ask GitHub for a newer version when the app starts and once a day |

---

## Building from Source

```bash
git clone https://github.com/Eurofurence-VR/UdonMQTT-VRPhone
cd UdonMQTT-VRPhone
dotnet build
```

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). The project targets `net10.0-windows` (WPF).

To build the two release files (portable ZIP and installer) into `out\release`:

```powershell
.\build-publish.ps1
```

The installer is an [NSIS](https://nsis.sourceforge.io) script in `installer/`; the build script downloads the NSIS version it needs. `tools/make-panel.ps1` composes the picture on the Status tab from the icons in `tools/win95`.

To produce a self-contained executable:

```bash
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

---

## Project Structure

```
UdonMQTT-VRPhone/
├── Core/               # VRPhone engine (SIP, MQTT, audio, phone discovery, Prometheus)
├── Services/           # Service lifecycle, config I/O, metrics reading, console capture, audio levels, tray icon, update check
├── ViewModels/         # MVVM view models (Main, Status, Phonebook, Settings, Update)
├── Controls/           # Classic 3D borders, level meter, icons read from Windows files
├── Converters/         # WPF value converters (bool → color/visibility, call result → color, uptime)
├── MainWindow.xaml     # Three-tab UI (Status, Phonebook, Settings)
└── App.xaml            # Application entry point and theme resources
```

---

## License

The code of this repository is under the MIT License, see [LICENSE](LICENSE). The libraries in the download have licenses of their own, listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). One of them restricts the use of the application as a whole: **SIPSorcery** (SIP and voice) does not permit use, modification or distribution inside Israel and the Occupied Territories.

The icons in `tools/win95` and the picture on the Status tab made from them are Microsoft's artwork and not covered by the MIT License.

The release build stops when a library or its version is missing from THIRD-PARTY-NOTICES.txt.
