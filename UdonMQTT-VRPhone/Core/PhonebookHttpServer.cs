using System.Net;
using System.Text;

namespace VRPhoneController
{
    /// <summary>
    /// Serves the phonebook as a plain-text file over HTTP on localhost so the
    /// VRChat client can download it periodically via string loading
    /// (https://creators.vrchat.com/worlds/udon/string-loading/).
    /// The payload format matches the old MQTT publish: one "Name\tNumber" line
    /// per entry, joined with '\n'.
    /// </summary>
    class PhonebookHttpServer
    {
        private static HttpListener? listener;
        private static readonly object serverLock = new object();
        private static bool serverStarted;
        private static string configFilePath = "";

        /// <summary>
        /// Starts the phonebook HTTP server.
        /// Call this once during startup (idempotent).
        /// </summary>
        public static void StartServer(Config config, string configPath)
        {
            lock (serverLock)
            {
                if (serverStarted)
                    return;

                try
                {
                    configFilePath = configPath;

                    var host = string.IsNullOrWhiteSpace(config.PhonebookHttpHost)
                        ? "127.0.0.1"
                        : config.PhonebookHttpHost;
                    var prefix = $"http://{host}:{config.PhonebookHttpPort}/";

                    listener = new HttpListener();
                    listener.Prefixes.Add(prefix);
                    listener.Start();
                    serverStarted = true;
                    PhoneStatus.PhonebookRunning = true;

                    _ = Task.Run(ListenLoop);

                    Console.WriteLine($"Phonebook HTTP server listening on {prefix}phonebook.txt");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Failed to start phonebook HTTP server: " + ex.Message);
                    try { listener?.Close(); } catch { }
                    listener = null;
                }
            }
        }

        /// <summary>
        /// Stops the phonebook HTTP server.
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
                    listener?.Stop();
                    listener?.Close();
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    listener = null;
                    serverStarted = false;
                    PhoneStatus.PhonebookRunning = false;
                }
            }
        }

        private static async Task ListenLoop()
        {
            var l = listener;
            if (l == null) return;

            while (l.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await l.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Listener was stopped or disposed.
                    break;
                }

                _ = Task.Run(() => HandleRequest(ctx));
            }
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                var isPhonebookPath = path == "/" ||
                    path.Equals("/phonebook.txt", StringComparison.OrdinalIgnoreCase);

                if (ctx.Request.HttpMethod != "GET" || !isPhonebookPath)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                var text = BuildPhonebookText();
                var body = Encoding.UTF8.GetBytes(text);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                ctx.Response.ContentLength64 = body.Length;
                ctx.Response.OutputStream.Write(body, 0, body.Length);
                ctx.Response.Close();

                PhoneStatus.PhonebookFetched();
                var entryCount = text.Length == 0 ? 0 : text.Count(c => c == '\n') + 1;
                Console.WriteLine($"[PHONEBOOK] Phonebook fetched via HTTP ({entryCount} entries).");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PHONEBOOK] HTTP request failed: {ex.Message}");
                try { ctx.Response.Abort(); } catch { }
            }
        }

        /// <summary>
        /// Builds the phonebook payload, stopping at the first fully empty slot.
        /// Reloads the config from disk so GUI edits are served immediately.
        /// </summary>
        private static string BuildPhonebookText()
        {
            var config = Config.LoadOrCreateConfig(configFilePath);
            var allEntries = config.PhonebookEntries ?? new List<PhonebookEntry>();

            var entries = allEntries
                .TakeWhile(e => !string.IsNullOrWhiteSpace(e.Name) || !string.IsNullOrWhiteSpace(e.Number))
                .ToList();

            return string.Join("\n", entries.Select(e => $"{e.Name}\t{e.Number}"));
        }
    }
}
