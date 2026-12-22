using System.IO;

namespace VRPhoneGUI.Services
{
    /// <summary>
    /// Manages the VRPhoneManager lifecycle for the GUI: starts, stops, and
    /// captures console output so the UI can display it in the log view.
    /// </summary>
    public class VRPhoneService : IDisposable
    {
        private VRPhoneController.VRPhoneManager? _manager;
        private GuiConsoleCopy? _consoleCopy;

        // Serializes Start/Stop so a restart (Stop immediately followed by Start, or a
        // failed Start followed by a retry) can never run two StartCoreAsync bodies
        // concurrently and leak a second live VRPhoneManager — the cause of the
        // "two MQTT sessions / every command executed twice" bug.
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public bool IsRunning { get; private set; }

        /// <summary>
        /// The running manager's own config snapshot (null while stopped). Hot-applies via
        /// <see cref="ApplyHotConfig"/> update it, so diffing a saved config against it yields
        /// exactly the changes that still need a service restart.
        /// </summary>
        public VRPhoneController.Config? RunningConfig { get; private set; }

        public event Action<string>?  LogLine;
        public event EventHandler?    Started;
        public event EventHandler?    Stopped;
        public event Action<string>?  StartFailed;

        // ── Lifecycle ─────────────────────────────────────────────────────────

        /// <summary>
        /// Starts the VRPhone service asynchronously. Fires <see cref="Started"/> on
        /// success or <see cref="StartFailed"/> with a message on failure.
        /// </summary>
        public void Start(VRPhoneController.Config config)
        {
            if (IsRunning) return;
            RunStartTask(config, skipIfRunning: true);
        }

        /// <summary>Stops (if running) and starts with the given config, under the same gate.</summary>
        public void Restart(VRPhoneController.Config config)
            => RunStartTask(config, skipIfRunning: false);

        /// <summary>Pushes hot-reloadable settings into the running manager. Returns false when not running.</summary>
        public bool ApplyHotConfig(VRPhoneController.Config config)
        {
            var manager = _manager;
            if (manager == null || !IsRunning) return false;
            manager.ApplyConfig(config.Clone());
            return true;
        }

        /// <summary>Seats the ingame phone. Does nothing when not running.</summary>
        public void SeatPhone()
        {
            var manager = _manager;
            if (manager != null && IsRunning) _ = manager.SeatPhone();
        }

        private void RunStartTask(VRPhoneController.Config config, bool skipIfRunning)
        {
            Task.Run(async () =>
            {
                bool started = false;
                string? failure = null;

                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (skipIfRunning && IsRunning) return;
                    await StartCoreAsync(config).ConfigureAwait(false);
                    started = true;
                }
                catch (Exception ex)
                {
                    // A start that failed after partially wiring up must not leave a
                    // half-built manager behind for the next Start to leak past.
                    try { await TeardownAsync().ConfigureAwait(false); } catch { }
                    failure = ex.Message;
                }
                finally { _gate.Release(); }

                // Raise completion events OUTSIDE the gate. The GUI handlers marshal to
                // the UI thread with a synchronous Dispatcher.Invoke; firing them while
                // holding the gate would let Dispose (which waits on the gate from the UI
                // thread) deadlock the window close.
                if (started) RaiseStarted();
                else if (failure != null) RaiseStartFailed(failure);
            });
        }

        /// <summary>Stops the service. Fires <see cref="Stopped"/> when done.</summary>
        public void Stop()
        {
            Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try { await TeardownAsync().ConfigureAwait(false); }
                finally { _gate.Release(); }

                RaiseStopped(); // outside the gate — see Start()
            });
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private async Task StartCoreAsync(VRPhoneController.Config config)
        {
            // Tear down any prior manager/console first. A restart or a previously
            // failed start can leave an old VRPhoneManager alive (its MQTT reconnect
            // loop still running); building a second one on top of it is exactly what
            // produced duplicate commands and double-emitted call state.
            await TeardownAsync().ConfigureAwait(false);

            // The service owns its own snapshot: GUI edits only reach a running manager
            // through ApplyHotConfig or a restart, never by mutating a shared object.
            config = config.Clone();
            RunningConfig = config;

            // ---- Log file setup ----
            string storageFolder = ConfigService.DataDir;
            Directory.CreateDirectory(storageFolder);

            const string LOG_FILE_PREFIX    = "VRPhoneCTRL_";
            const string LOG_FILE_SUFFIX    = ".log";
            const int    MAX_SAVED_LOG_FILES = 5;

            string[] logFilenames = Directory.GetFiles(storageFolder, "*.log");
            if (logFilenames.Length >= MAX_SAVED_LOG_FILES)
            {
                var sorted = logFilenames
                    .Select(f => (path: f, time: File.GetCreationTime(f)))
                    .OrderBy(x => x.time)
                    .ToArray();
                int toDelete = sorted.Length - MAX_SAVED_LOG_FILES + 1;
                for (int i = 0; i < toDelete; i++)
                {
                    try { File.Delete(sorted[i].path); } catch { }
                }
            }

            string fileDate  = DateTime.Now.ToString("dd-MM-yyyy_HH-mm-ss");
            string logPath   = Path.Combine(storageFolder, LOG_FILE_PREFIX + fileDate + LOG_FILE_SUFFIX);

            _consoleCopy = new GuiConsoleCopy(logPath);
            _consoleCopy.LineWritten += line => LogLine?.Invoke(line);
            // Mirror console logs to MQTT (base topic + "/logs"). _manager is set below;
            // the field is read at invocation time, so logs published after startup are forwarded.
            _consoleCopy.LineWritten += line => _manager?.PublishLog(line);

            // Surface any command-line overrides in the log (they take precedence, but aren't saved)
            if (ConfigService.Overrides.Count > 0)
            {
                Console.WriteLine($"Applying {ConfigService.Overrides.Count} command-line override(s) (not persisted):");
                foreach (var line in ConfigOverrides.Describe(ConfigService.Overrides))
                    Console.WriteLine("  " + line);
            }

            // ---- Prometheus ----
            VRPhoneController.PrometheusMetricsNet.StartServer(config);

            // ---- Phonebook HTTP server (VRChat string loading) ----
            VRPhoneController.PhonebookHttpServer.StartServer(config, ConfigService.ConfigFilePath);

            // ---- VRPhone Manager ----
            _manager = new VRPhoneController.VRPhoneManager(config);
            await _manager.ConnectAsync().ConfigureAwait(false);

            IsRunning = true;
            // Started is raised by the caller after the gate is released.
        }

        /// <summary>
        /// Fully releases the current manager, servers, and console capture. Idempotent
        /// and safe to call when nothing is running — used both by Stop and at the top
        /// of every Start so a fresh run never stacks on a leaked one. Disposing the
        /// old <see cref="GuiConsoleCopy"/> here (before Start makes a new one) restores
        /// Console.Out to the true original, so the new log file actually receives output
        /// instead of writing through a disposed writer chain.
        /// </summary>
        private async Task TeardownAsync()
        {
            IsRunning = false;
            RunningConfig = null;

            var manager = _manager;
            _manager = null;
            if (manager != null)
            {
                try { await manager.DisconnectAsync().ConfigureAwait(false); }
                catch { /* ignore */ }
            }

            try { VRPhoneController.PrometheusMetricsNet.StopServer(); } catch { }
            try { VRPhoneController.PhonebookHttpServer.StopServer(); } catch { }

            var consoleCopy = _consoleCopy;
            _consoleCopy = null;
            try { consoleCopy?.Dispose(); } catch { }
        }

        // Completion events run on a worker thread; the GUI handlers hop to the UI
        // thread themselves. Swallow exceptions (e.g. Dispatcher already shutting down
        // during window close) so a late event can't fault the background task.
        private void RaiseStarted()      { try { Started?.Invoke(this, EventArgs.Empty); } catch { } }
        private void RaiseStopped()      { try { Stopped?.Invoke(this, EventArgs.Empty); } catch { } }
        private void RaiseStartFailed(string msg) { try { StartFailed?.Invoke(msg); } catch { } }

        public void Dispose()
        {
            // Runs on the UI thread at window close. Do NOT block the UI thread on the
            // gate: an in-flight Start/Stop that already released the gate may still be
            // marshalling a completion event to this same UI thread, and blocking here
            // would deadlock. Tear down on a worker (Teardown raises no UI events), bound
            // the wait, and take the gate only if it is free so we don't corrupt an
            // in-flight op's manager/console state.
            try
            {
                Task.Run(async () =>
                {
                    bool acquired = await _gate.WaitAsync(3000).ConfigureAwait(false);
                    try { await TeardownAsync().ConfigureAwait(false); }
                    finally { if (acquired) _gate.Release(); }
                }).Wait(5000);
            }
            catch { /* best-effort shutdown */ }
        }
    }
}
