using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeekHarness.Bridge
{
    /// <summary>
    /// Loopback HTTP endpoint the DeepSeek Harness permission hook talks to.
    /// Binds to 127.0.0.1 on the first free port and validates a bearer token on
    /// every request, so no other local process can drive the Visual Studio diff UI.
    /// </summary>
    /// <remarks>
    /// Hand-rolled over <see cref="HttpListener"/> on purpose: the assembly must ship
    /// inside a VSIX with zero NuGet dependencies and load in the devenv process.
    /// </remarks>
    public sealed class BridgeServer : IDisposable
    {
        /// <summary>Header the hook uses to present the lock file's auth token.</summary>
        public const string AuthHeader = "x-dsh-vs-authorization";

        // Compatibility declaration, not authentication. A legacy gate maps
        // accept:true to a final allow instead of continuing DSH's checks.
        public const string ReviewHeader = "x-dsh-vs-review";
        public const string ReviewMode = "continue-v2";
        public const string RequestHeader = "x-dsh-vs-request-id";

        // Model call ids can recur. The gate generates a new random id for each HTTP attempt.
        private readonly object _reviewLock = new object();
        private readonly Dictionary<Guid, CancellationTokenSource> _reviews = new Dictionary<Guid, CancellationTokenSource>();
        private readonly Dictionary<Guid, DateTime> _earlyCancels = new Dictionary<Guid, DateTime>();

        private readonly HttpListener _listener = new HttpListener();
        private readonly string _authToken;
        private readonly IWorkspaceMatcher _workspaceMatcher;
        private readonly Action<string> _log;
        private readonly McpEndpoint _mcp;
        private bool _disposed;

        /// <summary>
        /// Handles one gated change. Implementations show the diff UI and return the
        /// user's decision; they must not throw for user-driven outcomes.
        /// </summary>
        public Func<PermissionRequest, Task<PermissionDecision>> PermissionHandler { get; set; }

        /// <summary>
        /// Supplies the IDE tools for each request. Discovery runs off the UI thread.
        /// </summary>
        public Func<IIdeTool[]> ToolProvider { get; set; }

        /// <summary>
        /// Dispatches a tool to the host, which handles IDE thread affinity.
        /// </summary>
        public Func<IIdeTool, IReadOnlyDictionary<string, string>, string> ToolInvoker { get; set; }

        /// <summary>Port actually bound. Valid only after <see cref="Start"/>.</summary>
        public int Port { get; private set; }

        /// <summary>Token a hook must present. Valid only after construction.</summary>
        public string AuthToken => _authToken;

        public BridgeServer(IWorkspaceMatcher workspaceMatcher, Action<string> log = null, string authToken = null)
        {
            _workspaceMatcher = workspaceMatcher ?? throw new ArgumentNullException(nameof(workspaceMatcher));
            _log = log ?? (_ => { });
            _authToken = string.IsNullOrEmpty(authToken) ? Guid.NewGuid().ToString("D") : authToken;

            // Tools are resolved lazily: the package builds them after the solution loads.
            _mcp = new McpEndpoint(() => ToolProvider?.Invoke() ?? new IIdeTool[0], _log);
            _mcp.ToolInvoker = (tool, args) => ToolInvoker?.Invoke(tool, args)
                ?? throw new InvalidOperationException("this Visual Studio instance serves no tools");
        }

        /// <summary>
        /// Binds the first free loopback port and starts serving. Throws when no port
        /// could be bound; callers should treat that as "the gate is unavailable".
        /// </summary>
        public void Start(int preferredPort = 0)
        {
            Port = preferredPort > 0 ? preferredPort : FindFreePort();

            // HttpListener needs the trailing slash and an explicit host. Loopback only:
            // a wildcard prefix would trigger a Windows Firewall prompt and widen exposure.
            _listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
            _listener.Start();
            _listener.BeginGetContext(OnContext, null);
            _log("bridge listening on http://127.0.0.1:" + Port + "/");
        }

        /// <summary>Probes a port by binding it, so two instances never race for one lock file name.</summary>
        public static int FindFreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private void OnContext(IAsyncResult ar)
        {
            if (_disposed) return;

            HttpListenerContext context = null;
            try
            {
                context = _listener.EndGetContext(ar);
            }
            catch (HttpListenerException) { return; }   // listener stopped
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; }

            // Keep accepting while this request is handled.
            try { _listener.BeginGetContext(OnContext, null); }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }

            // Handle off the accept thread: the diff decision can take hours.
            Task.Run(() => HandleAsync(context));
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                var path = (context.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (path.Length == 0) path = "/";

                if (!IsAuthorized(context.Request))
                {
                    _log("rejected unauthorized request to " + path);
                    await WriteJsonAsync(context, 401, "{\"error\":\"unauthorized\"}").ConfigureAwait(false);
                    return;
                }

                switch (path)
                {
                    case "/health":
                        await WriteJsonAsync(context, 200, "{\"ok\":true,\"port\":" + Port + "}").ConfigureAwait(false);
                        return;

                    case "/permission":
                    case "/permission/check":
                        await HandlePermissionAsync(context, path == "/permission/check").ConfigureAwait(false);
                        return;

                    case "/permission/cancel":
                        if (context.Request.HttpMethod != "POST" ||
                            !Guid.TryParseExact(context.Request.Headers[RequestHeader], "D", out var id) || id == Guid.Empty)
                        {
                            await WriteJsonAsync(context, 400, "{\"error\":\"invalid cancellation\"}").ConfigureAwait(false);
                            return;
                        }
                        lock (_reviewLock)
                        {
                            if (_reviews.TryGetValue(id, out var source)) source.Cancel();
                            else
                            {
                                // The cancel can arrive while the proposal body is still in transit.
                                if (_earlyCancels.Count >= 256)
                                {
                                    foreach (var key in new List<Guid>(_earlyCancels.Keys))
                                        if (_earlyCancels[key] < DateTime.UtcNow) _earlyCancels.Remove(key);
                                }
                                if (_earlyCancels.Count < 256) _earlyCancels[id] = DateTime.UtcNow.AddMinutes(2);
                            }
                        }
                        await WriteJsonAsync(context, 200, "{\"cancelled\":true}").ConfigureAwait(false);
                        return;

                    case "/mcp":
                        // Earlier clients can reuse the same connection in unrelated
                        // sessions and have no workspace binding.
                        await WriteJsonAsync(context, 409,
                            "{\"error\":\"Update the VS gate and VSIX together and restart DSH.\"}").ConfigureAwait(false);
                        return;

                    case "/mcp/v2":
                        await HandleMcpAsync(context).ConfigureAwait(false);
                        return;

                    default:
                        await WriteJsonAsync(context, 404, "{\"error\":\"not found\"}").ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception ex)
            {
                _log("request failed: " + ex);
                try { await WriteJsonAsync(context, 500, "{\"error\":\"internal\"}").ConfigureAwait(false); }
                catch { /* client already gone */ }
            }
            finally
            {
                try { context.Response.Close(); } catch { }
            }
        }

        /// <summary>
        /// Serves the Model Context Protocol surface. One JSON-RPC message per POST; the
        /// reply is always JSON, which the client accepts alongside SSE.
        /// </summary>
        private async Task HandleMcpAsync(HttpListenerContext context)
        {
            // Mounted DSH clients identify their startup directory. Validate even
            // explicit credentials, which may have been inherited by another shell.
            var origin = context.Request.Headers["x-dsh-vs-cwd"];
            if (string.IsNullOrWhiteSpace(origin) || !MatchesMcpOrigin(origin))
            {
                await WriteJsonAsync(context, 403, "{\"error\":\"VS workspace mismatch\"}").ConfigureAwait(false);
                return;
            }
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            var result = _mcp.Handle(body);

            if (result.Body == null)
            {
                context.Response.StatusCode = result.Status;
                context.Response.ContentLength64 = 0;
                return;
            }

            await WriteJsonAsync(context, result.Status, result.Body).ConfigureAwait(false);
        }

        private bool MatchesMcpOrigin(string origin)
        {
            try
            {
                var path = Uri.UnescapeDataString(origin);
                if (!Path.IsPathRooted(path)) return false;
                var cwd = Path.GetFullPath(path).TrimEnd('\\', '/');
                foreach (var item in _workspaceMatcher.WorkspaceFolders)
                {
                    var folder = Path.GetFullPath(item).TrimEnd('\\', '/');
                    if (cwd.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                        cwd.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                ex is PathTooLongException || ex is UriFormatException) { return false; }
            return false;
        }

        private async Task HandlePermissionAsync(HttpListenerContext context, bool recheck)
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            PermissionRequest request;
            try
            {
                request = ParsePermissionRequest(body);
                request.IsRecheck = recheck;
            }
            catch (Exception ex)
            {
                _log("malformed /permission body: " + ex.Message);
                await WriteJsonAsync(context, 400, "{\"error\":\"malformed request\"}").ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrWhiteSpace(request.FilePath))
            {
                await WriteJsonAsync(context, 400, "{\"error\":\"filePath is required\"}").ConfigureAwait(false);
                return;
            }

            // Never gate a session that does not belong to this Visual Studio.
            if (!_workspaceMatcher.Owns(request.Cwd))
            {
                _log("declining to gate session in " + request.Cwd + " (not this workspace)");
                await WriteJsonAsync(context, 200, PermissionDecision.DeclineToGate("not this workspace").ToJson())
                    .ConfigureAwait(false);
                return;
            }

            // A non-200 response is a transport failure to the old client. Send
            // a verdict it actually understands, before showing any diff.
            if (!string.Equals(context.Request.Headers[ReviewHeader], ReviewMode, StringComparison.Ordinal))
            {
                const string reason = "Incompatible VS gate. Update or remove the standalone dsh-plugin-vs-gate " +
                    "in the active DSH profile, then restart Visual Studio and DSH.";
                _log(reason);
                await WriteJsonAsync(context, 200, PermissionDecision.Rejected(reason).ToJson()).ConfigureAwait(false);
                return;
            }

            var handler = PermissionHandler;
            if (handler == null)
            {
                await WriteJsonAsync(context, 503, PermissionDecision.DeclineToGate("no handler").ToJson())
                    .ConfigureAwait(false);
                return;
            }

            var key = context.Request.Headers[RequestHeader];
            var id = Guid.NewGuid();
            if (key != null && (!Guid.TryParseExact(key, "D", out id) || id == Guid.Empty))
            {
                await WriteJsonAsync(context, 400, "{\"error\":\"invalid request id\"}").ConfigureAwait(false);
                return;
            }
            PermissionDecision decision;
            using (var cancel = new CancellationTokenSource())
            {
                lock (_reviewLock)
                {
                    if (_disposed || _reviews.ContainsKey(id) || _earlyCancels.Remove(id)) cancel.Cancel();
                    else _reviews.Add(id, cancel);
                }
                request.Cancellation = cancel.Token;
                try
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    decision = await handler(request).ConfigureAwait(false) ?? PermissionDecision.DeclineToGate("no decision");
                }
                catch (OperationCanceledException)
                {
                    decision = PermissionDecision.Rejected("Review cancelled.");
                }
                catch (Exception ex)
                {
                    _log("permission handler threw: " + ex);
                    decision = PermissionDecision.DeclineToGate("handler failed");
                }
                finally
                {
                    lock (_reviewLock)
                        if (_reviews.TryGetValue(id, out var current) && current == cancel) _reviews.Remove(id);
                }
                if (cancel.IsCancellationRequested) decision = PermissionDecision.Rejected("Review cancelled.");
            }

            // The workspace mismatch above is a deliberate hand-off. Once
            // ownership is established, a missing verdict is a failed review.
            // A successful recheck is never a review verdict.
            var result = recheck && decision.Accept ? "{\"valid\":true}" : decision.ToJson();
            await WriteJsonAsync(context, decision.Ask ? 503 : 200, result).ConfigureAwait(false);
        }

        private bool IsAuthorized(HttpListenerRequest request)
        {
            var presented = request.Headers[AuthHeader];
            if (string.IsNullOrEmpty(presented) || presented.Length != _authToken.Length) return false;

            // Fixed-time compare: the token is loopback-only, but there is no reason to leak
            // its length or prefix through timing.
            var diff = 0;
            for (var i = 0; i < presented.Length; i++) diff |= presented[i] ^ _authToken[i];
            return diff == 0;
        }

        private static async Task WriteJsonAsync(HttpListenerContext context, int status, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await context.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }

        // Look at top-level keys only. Proposed file contents are unrestricted
        // text and can themselves be strings such as "cwd" or "callId".
        internal static PermissionRequest ParsePermissionRequest(string json, bool child = false)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in JsonRpc.Members(json))
            {
                if (fields.ContainsKey(member.Key)) throw new FormatException("Duplicate review field.");
                fields.Add(member.Key, member.Value);
            }

            string Text(string key)
            {
                if (!fields.TryGetValue(key, out var raw) || raw == "null") return null;
                return JsonRpc.ReadQuoted(raw, 0, out _) ?? throw new FormatException("Invalid " + key + ".");
            }

            var pid = 0;
            if (fields.TryGetValue("pid", out var value) && value != "null" &&
                !int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out pid))
                throw new FormatException("Invalid pid.");

            if (fields.TryGetValue("changes", out var array))
            {
                if (child || fields.ContainsKey("filePath") || string.IsNullOrWhiteSpace(Text("cwd")))
                    throw new FormatException("Invalid review batch.");
                var changes = new List<PermissionRequest>();
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in JsonRpc.ArrayValues(array))
                {
                    var change = ParsePermissionRequest(item, true);
                    if (changes.Count >= 64 || change.CurrentContents == null || string.IsNullOrWhiteSpace(change.FilePath) ||
                        (change.Operation == "create" && change.CurrentContents.Length != 0) ||
                        (change.Operation == "delete" && change.NewContents.Length != 0) ||
                        !Path.IsPathRooted(change.FilePath) || !paths.Add(Path.GetFullPath(change.FilePath)) ||
                        (change.Operation != "create" && change.Operation != "update" && change.Operation != "delete"))
                        throw new FormatException("Invalid change in batch.");
                    changes.Add(change);
                }
                if (changes.Count == 0) throw new FormatException("Empty review batch.");
                return new PermissionRequest { Changes = changes, Cwd = Text("cwd"), CallId = Text("callId"),
                    FilePath = changes[0].FilePath, Pid = pid };
            }
            var request = new PermissionRequest
            {
                Operation = Text("operation"),
                FilePath = Text("filePath"),
                CurrentContents = Text("currentContents"),
                NewContents = Text("newContents"),
                Cwd = Text("cwd"),
                PermissionMode = Text("permissionMode"),
                TranscriptPath = Text("transcriptPath"),
                Pid = pid,
                CallId = Text("callId")
            };
            if ((!child && string.IsNullOrWhiteSpace(request.Cwd)) || request.NewContents == null)
                throw new FormatException("Missing cwd or newContents.");
            return request;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_reviewLock)
                foreach (var source in _reviews.Values) source.Cancel();

            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }
}
