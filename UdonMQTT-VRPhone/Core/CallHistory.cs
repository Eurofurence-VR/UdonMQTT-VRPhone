using System;
using System.Collections.Generic;

namespace VRPhoneController
{
    /// <summary>How far a call attempt got. Everything below <see cref="Answered"/>
    /// means the caller never reached anyone.</summary>
    enum CallOutcome
    {
        Ringing,    // still in progress
        Answered,
        Missed,     // incoming, never picked up (remote CANCEL / no-ring timeout)
        NoAnswer,   // outgoing, remote never picked up
        Busy,       // 486 — already on a call
        NoPhone,    // 480 — no ingame phone matched (RequireDiscoveredPhone gate)
        Offline,    // 503 — MQTT was down, so nothing ingame could have rung
        Rejected,   // explicit reject (self-call)
    }

    class CallRecord
    {
        public DateTime StartedLocal { get; init; }
        public bool Outgoing { get; init; }
        public string Number { get; init; } = "unknown";
        public string? DisplayName { get; init; }
        public CallOutcome Outcome { get; set; }
        /// <summary>Talk time. Only meaningful once <see cref="Outcome"/> is Answered.</summary>
        public TimeSpan Duration { get; set; }
    }

    /// <summary>
    /// Bounded in-memory log of recent call attempts, feeding the Status tab's
    /// "Last calls" list. Deliberately not persisted — same lifetime as the
    /// bridge's subscription list, and a restart is not a call event.
    ///
    /// Written from SIP callbacks on arbitrary threads, read from the GUI timer,
    /// so every access takes the lock.
    /// </summary>
    static class CallHistory
    {
        public const int MaxEntries = 20;

        private static readonly object gate = new object();
        private static readonly List<CallRecord> entries = new();   // newest first
        private static CallRecord? current;
        private static DateTime answeredAtUtc;

        /// <summary>Bumped on every mutation so the GUI can skip rebuilding an
        /// unchanged list (the status timer ticks every 2 s).</summary>
        private static int version;
        public static int Version { get { lock (gate) return version; } }

        /// <summary>Starts a new attempt and shows it immediately as Ringing.</summary>
        public static void Begin(bool outgoing, string? number, string? displayName)
        {
            lock (gate)
            {
                // A new call without the previous one being finalised means we missed
                // an end event — close it off rather than leaking a stuck "ringing" row.
                CompleteLocked();

                current = new CallRecord
                {
                    StartedLocal = DateTime.Now,
                    Outgoing = outgoing,
                    Number = string.IsNullOrWhiteSpace(number) ? "unknown" : number,
                    DisplayName = displayName,
                    Outcome = CallOutcome.Ringing,
                };
                Push(current);
            }
        }

        /// <summary>The attempt under way with its talk time so far, or null.</summary>
        public static (CallRecord Call, TimeSpan TalkTime)? Current
        {
            get
            {
                lock (gate)
                {
                    if (current == null) return null;
                    var talk = current.Outcome == CallOutcome.Answered ? DateTime.UtcNow - answeredAtUtc : TimeSpan.Zero;
                    return (Copy(current), talk);
                }
            }
        }

        public static void MarkAnswered()
        {
            lock (gate)
            {
                if (current == null || current.Outcome == CallOutcome.Answered) return;
                current.Outcome = CallOutcome.Answered;
                answeredAtUtc = DateTime.UtcNow;
                version++;
            }
        }

        /// <summary>Finalises the in-flight attempt. Idempotent — the state machine
        /// emits both "ended" and "idle", and some paths emit neither.</summary>
        public static void Complete()
        {
            lock (gate) CompleteLocked();
        }

        /// <summary>Records an attempt that was rejected before it ever rang.</summary>
        public static void AddRejected(string? number, CallOutcome outcome)
        {
            PrometheusMetricsNet.IncrementCallResult(outcome);
            lock (gate)
            {
                Push(new CallRecord
                {
                    StartedLocal = DateTime.Now,
                    Outgoing = false,
                    Number = string.IsNullOrWhiteSpace(number) ? "unknown" : number,
                    Outcome = outcome,
                });
            }
        }

        public static IReadOnlyList<CallRecord> Snapshot()
        {
            lock (gate)
            {
                // Copy the records too: the caller reads them off the GUI thread while
                // Duration/Outcome may still be mutated on a SIP thread.
                var copy = new List<CallRecord>(entries.Count);
                foreach (var e in entries)
                {
                    copy.Add(Copy(e));
                }
                return copy;
            }
        }

        // ── helpers (call with the lock held) ─────────────────────────────────
        private static CallRecord Copy(CallRecord e) => new()
        {
            StartedLocal = e.StartedLocal,
            Outgoing = e.Outgoing,
            Number = e.Number,
            DisplayName = e.DisplayName,
            Outcome = e.Outcome,
            Duration = e.Duration,
        };

        private static void CompleteLocked()
        {
            if (current == null) return;

            if (current.Outcome == CallOutcome.Answered)
                current.Duration = DateTime.UtcNow - answeredAtUtc;
            else if (current.Outcome == CallOutcome.Ringing)
                current.Outcome = current.Outgoing ? CallOutcome.NoAnswer : CallOutcome.Missed;

            PrometheusMetricsNet.IncrementCallResult(current.Outcome);
            current = null;
            version++;
        }

        private static void Push(CallRecord record)
        {
            entries.Insert(0, record);
            while (entries.Count > MaxEntries)
                entries.RemoveAt(entries.Count - 1);
            version++;
        }
    }
}
