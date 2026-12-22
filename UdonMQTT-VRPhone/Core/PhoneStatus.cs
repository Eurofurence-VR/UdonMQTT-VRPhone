using SIPSorcery.Net;

namespace VRPhoneController
{
    /// <summary>
    /// What the running phone knows about itself beyond plain numbers: reasons, names and times for
    /// the Status tab. Written by the engine on any thread, read by the GUI and by the metrics.
    /// </summary>
    static class PhoneStatus
    {
        // ── SIP ───────────────────────────────────────────────────────────────
        private static volatile string sipText = "Stopped";
        /// <summary>The registration in words, with the reason when there is none.</summary>
        public static string SipText { get => sipText; set => sipText = value; }

        // ── Call ──────────────────────────────────────────────────────────────
        private static volatile string callState = "idle";
        public static string CallState { get => callState; set => callState = value; }

        // ── Ingame phone ──────────────────────────────────────────────────────
        private static long phoneSeenUnixMs;
        private static volatile bool phoneMatched;
        private static volatile bool phoneWrongName;

        public static bool PhoneMatched => phoneMatched;
        /// <summary>The matched phone listens to other topics than this helper: PlayerName differs in case.</summary>
        public static bool PhoneWrongName { get => phoneWrongName; set => phoneWrongName = value; }
        /// <summary>Unix milliseconds of the matched phone's last announcement, 0 = none yet.</summary>
        public static long PhoneSeenUnixMs => Interlocked.Read(ref phoneSeenUnixMs);

        public static void SetPhoneMatched(bool matched)
        {
            if (matched) Interlocked.Exchange(ref phoneSeenUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            else phoneWrongName = false;
            phoneMatched = matched;
        }

        // ── Audio devices ─────────────────────────────────────────────────────
        /// <param name="Name">Device in use.</param>
        /// <param name="Configured">Name from the settings, empty for the Windows default.</param>
        /// <param name="Found">False when the configured device does not exist and the default is used.</param>
        /// <param name="Available">Whether the device in use is present.</param>
        public sealed record AudioDevice(string Name, string Configured, bool Found, bool Available);

        private static volatile AudioDevice playback = new("", "", true, false);
        private static volatile AudioDevice recording = new("", "", true, false);
        public static AudioDevice Playback { get => playback; set => playback = value; }
        public static AudioDevice Recording { get => recording; set => recording = value; }

        // ── Phonebook server ──────────────────────────────────────────────────
        private static volatile bool phonebookRunning;
        private static long phonebookRequests, phonebookFetchedUnixMs;

        public static bool PhonebookRunning { get => phonebookRunning; set => phonebookRunning = value; }
        public static long PhonebookRequests => Interlocked.Read(ref phonebookRequests);
        /// <summary>Unix milliseconds of the last download, 0 = none yet.</summary>
        public static long PhonebookFetchedUnixMs => Interlocked.Read(ref phonebookFetchedUnixMs);

        public static void PhonebookFetched()
        {
            Interlocked.Increment(ref phonebookRequests);
            Interlocked.Exchange(ref phonebookFetchedUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        /// <summary>The state of a phone that is not running. Totals stay.</summary>
        public static void Reset()
        {
            SipText = "Stopped";
            CallState = "idle";
            SetPhoneMatched(false);
            Interlocked.Exchange(ref phoneSeenUnixMs, 0);
            Playback = Recording = new AudioDevice("", "", true, false);
        }
    }

    /// <summary>
    /// Counts the voice packets of all calls. Losses come from the gaps in the RTP sequence numbers,
    /// so they are what the network lost on the way here.
    /// </summary>
    static class RtpStats
    {
        private static readonly object gate = new();
        private static VoiceStream? current;
        private static long received, lost, sent;      // finished streams

        private sealed class VoiceStream
        {
            public required RTPSession Session;
            public long Received, LostBefore;
            public uint Ssrc;
            public long First = -1, Highest, InSeries;
            public long LastReceivedMs;
            private long _sent;

            public long Lost => LostBefore + (First < 0 ? 0 : Math.Max(0, Highest - First + 1 - InSeries));
            /// <summary>The session forgets its count when the call ends, so the highest one seen stays.</summary>
            public long Sent => _sent = Math.Max(_sent, Session?.AudioRtcpSession?.PacketsSentCount ?? 0);
        }

        /// <summary>Follows the media session of a call until the next one or <see cref="Detach"/>.</summary>
        public static void Attach(RTPSession session)
        {
            lock (gate)
            {
                FinishLocked();
                current = new VoiceStream { Session = session };
            }
            session.OnRtpPacketReceived += (_, media, packet) =>
            {
                if (media == SDPMediaTypesEnum.audio) Received(session, packet.Header);
            };
            // keypad tones travel in the same numbered stream, but come through this event only
            session.OnRtpEvent += (_, _, header) => Received(session, header);
        }

        public static void Detach()
        {
            lock (gate) FinishLocked();
        }

        private static void Received(RTPSession session, RTPHeader header)
        {
            lock (gate)
            {
                if (current == null || !ReferenceEquals(current.Session, session)) return;
                Count(current, header.SyncSource, header.SequenceNumber);
            }
        }

        /// <summary>Totals over all calls.</summary>
        public static (long Received, long Lost, long Sent) Totals
        {
            get
            {
                lock (gate)
                    return (received + (current?.Received ?? 0), lost + (current?.Lost ?? 0), sent + (current?.Sent ?? 0));
            }
        }

        /// <summary>The running call, with the milliseconds since the last packet (-1 = none arrived).</summary>
        public static (long Received, long Lost, long Sent, long SilentMs) Current
        {
            get
            {
                lock (gate)
                {
                    if (current == null) return (0, 0, 0, -1);
                    long silent = current.Received == 0 ? -1 : Environment.TickCount64 - current.LastReceivedMs;
                    return (current.Received, current.Lost, current.Sent, silent);
                }
            }
        }

        private static void FinishLocked()
        {
            if (current == null) return;
            received += current.Received;
            lost += current.Lost;
            sent += current.Sent;
            current = null;
        }

        private static void Count(VoiceStream s, uint ssrc, ushort seq)
        {
            s.Received++;
            s.LastReceivedMs = Environment.TickCount64;
            _ = s.Sent;
            long extended = seq;
            if (s.First >= 0 && ssrc == s.Ssrc)
            {
                // the 16 bit number wraps: take the value nearest to the highest one seen
                extended += s.Highest & ~0xFFFFL;
                if (extended < s.Highest - 0x8000) extended += 0x10000;
                else if (extended > s.Highest + 0x8000) extended -= 0x10000;
            }
            if (s.First < 0 || ssrc != s.Ssrc || Math.Abs(extended - s.Highest) > 3000)
            {
                // another source (early media, conference) numbers its packets anew
                s.LostBefore = s.Lost;
                s.Ssrc = ssrc;
                s.First = s.Highest = seq;
                s.InSeries = 1;
                return;
            }
            s.InSeries++;
            if (extended > s.Highest) s.Highest = extended;
        }

        /// <summary>Feeds one packet into a stream of its own; returns the losses so far.</summary>
        internal static Func<uint, ushort, long> TestStream()
        {
            var s = new VoiceStream { Session = null! };
            return (ssrc, seq) => { Count(s, ssrc, seq); return s.Lost; };
        }
    }
}
