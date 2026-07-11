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

        public bool IsRunning { get; private set; }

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
            Task.Run(async () =>
            {
                try   { await StartCoreAsync(config).ConfigureAwait(false); }
                catch (Exception ex) { StartFailed?.Invoke(ex.Message); }
            });
        }

        /// <summary>Stops the service. Fires <see cref="Stopped"/> when done.</summary>
        public void Stop()
        {
            Task.Run(async () => await StopCoreAsync().ConfigureAwait(false));
        }

        // ── Internal ──────────────────────────────────────────────────────────

        private async Task StartCoreAsync(VRPhoneController.Config config)
        {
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
            Started?.Invoke(this, EventArgs.Empty);
        }

        private async Task StopCoreAsync()
        {
            IsRunning = false;

            try { await (_manager?.DisconnectAsync() ?? Task.CompletedTask).ConfigureAwait(false); }
            catch { /* ignore */ }
            _manager = null;

            try { VRPhoneController.PrometheusMetricsNet.StopServer(); } catch { }
            try { VRPhoneController.PhonebookHttpServer.StopServer(); } catch { }

            _consoleCopy?.Dispose();
            _consoleCopy = null;

            Stopped?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (IsRunning)
                StopCoreAsync().Wait(5000);
        }
    }
}
