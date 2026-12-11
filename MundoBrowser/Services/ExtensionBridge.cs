using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MundoBrowser.Services;

public sealed record BridgeTabSnapshot(int Key, string Url, string Title, bool Active);

public sealed record ExtensionActionUpdate(
    string ExtensionId,
    string Kind,
    int? TabKey,
    int? ChromiumTabId,
    string? TabUrl,
    string? Text,
    string? Color,
    string? Title,
    string? IconPath);

public sealed record ExtensionBadgeSnapshot(
    string Text,
    string? BackgroundColor,
    string? TextColor,
    string? Title,
    string? IconPath);

/// <summary>
/// Lightweight loopback HTTP/SSE bridge connecting MundoBrowser's host tab state and badge UI
/// with WebView2 browser extension service workers and popup pages.
/// </summary>
public sealed class ExtensionBridge : IDisposable
{
    private sealed class MutableBadgeState
    {
        public string? Text;
        public string? BackgroundColor;
        public string? TextColor;
        public string? Title;
        public string? IconPath;
    }

    private sealed class ExtensionActionStore
    {
        public readonly MutableBadgeState Global = new();
        public readonly Dictionary<int, MutableBadgeState> PerTab = new();
    }

    private readonly object _stateLock = new();
    private readonly object _sseWriteLock = new();
    private readonly List<Stream> _sseStreams = [];
    private readonly Dictionary<string, ExtensionActionStore> _actionStores = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _chromiumTabIdToHostKey = new();
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private bool _disposed;
    private int _revision;
    private BridgeTabSnapshot? _activeTab;
    private IReadOnlyList<BridgeTabSnapshot> _tabs = [];

    public int Port { get; private set; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    public bool IsRunning => _listener != null && !_disposed;

    public event Action<string?>? ActionStateChanged;

    public void Start()
    {
        if (_disposed || _listener != null)
            return;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
    }

    public string GetBridgeConfigJson()
    {
        return JsonSerializer.Serialize(new { port = Port, token = Token });
    }

    public string GetPopupBootstrapScript()
    {
        if (!IsRunning)
            return string.Empty;

        string stateJson = BuildStateJson();
        return $"globalThis.__mundoBridge = {{ port: {Port}, token: {JsonSerializer.Serialize(Token)}, state: {stateJson} }};";
    }

    public void UpdateActiveTab(int? activeTabKey, string? activeUrl, string? activeTitle, IReadOnlyList<BridgeTabSnapshot> openTabs)
    {
        string? broadcastJson = null;
        bool activeChanged = false;

        lock (_stateLock)
        {
            var normalizedActive = activeTabKey.HasValue
                ? new BridgeTabSnapshot(activeTabKey.Value, activeUrl ?? string.Empty, activeTitle ?? string.Empty, true)
                : null;

            bool tabSwitched = _activeTab?.Key != normalizedActive?.Key;
            bool urlChanged = !string.Equals(_activeTab?.Url, normalizedActive?.Url, StringComparison.Ordinal);
            bool titleChanged = !string.Equals(_activeTab?.Title, normalizedActive?.Title, StringComparison.Ordinal);

            _activeTab = normalizedActive;
            _tabs = openTabs;

            if (tabSwitched || urlChanged || titleChanged)
            {
                _revision++;
                activeChanged = tabSwitched || urlChanged;
                broadcastJson = BuildEventPayloadJson("activeTabChanged", tabSwitched);
            }
        }

        if (broadcastJson != null)
            BroadcastSse(broadcastJson);

        if (activeChanged)
            ActionStateChanged?.Invoke(null);
    }

    public void ClearTabBadges(int tabKey)
    {
        bool hadState = false;
        lock (_stateLock)
        {
            foreach (var store in _actionStores.Values)
            {
                if (store.PerTab.Remove(tabKey))
                    hadState = true;
            }
        }

        if (hadState)
            ActionStateChanged?.Invoke(null);
    }

    public void UpdateTabNavigatingUrl(int tabKey, string navigatingUrl)
    {
        if (string.IsNullOrWhiteSpace(navigatingUrl))
            return;

        lock (_stateLock)
        {
            if (_activeTab?.Key == tabKey)
            {
                _activeTab = _activeTab with { Url = navigatingUrl };
            }

            if (_tabs.Count > 0)
            {
                var updated = new List<BridgeTabSnapshot>(_tabs.Count);
                foreach (var t in _tabs)
                    updated.Add(t.Key == tabKey ? t with { Url = navigatingUrl } : t);
                _tabs = updated;
            }
        }
    }

    public void ClearTabState(int tabKey)
    {
        bool hadState = false;
        lock (_stateLock)
        {
            foreach (var store in _actionStores.Values)
            {
                if (store.PerTab.Remove(tabKey))
                    hadState = true;
            }

            foreach (var kv in _chromiumTabIdToHostKey.Where(x => x.Value == tabKey).Select(x => x.Key).ToList())
                _chromiumTabIdToHostKey.Remove(kv);
        }

        if (hadState)
            ActionStateChanged?.Invoke(null);
    }

    public void NotifyActionClicked(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
            return;

        string payload;
        lock (_stateLock)
        {
            payload = JsonSerializer.Serialize(new
            {
                type = "actionClicked",
                extId = extensionId,
                rev = _revision,
                activeTab = _activeTab == null ? null : new { key = _activeTab.Key, url = _activeTab.Url, title = _activeTab.Title }
            });
        }

        BroadcastSse(payload);
    }

    public ExtensionBadgeSnapshot GetEffectiveBadgeState(string extensionId, int? activeTabKey)
    {
        lock (_stateLock)
        {
            if (!_actionStores.TryGetValue(extensionId, out var store))
                return new ExtensionBadgeSnapshot(string.Empty, null, null, null, null);

            MutableBadgeState? tabState = activeTabKey.HasValue && store.PerTab.TryGetValue(activeTabKey.Value, out var ts)
                ? ts
                : null;

            string text = tabState?.Text ?? store.Global.Text ?? string.Empty;
            string? bg = tabState?.BackgroundColor ?? store.Global.BackgroundColor;
            string? fg = tabState?.TextColor ?? store.Global.TextColor;
            string? title = tabState?.Title ?? store.Global.Title;
            string? iconPath = tabState?.IconPath ?? store.Global.IconPath;

            return new ExtensionBadgeSnapshot(text, bg, fg, title, iconPath);
        }
    }

    internal void ApplyActionUpdate(ExtensionActionUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.ExtensionId))
            return;

        lock (_stateLock)
        {
            if (!_actionStores.TryGetValue(update.ExtensionId, out var store))
            {
                store = new ExtensionActionStore();
                _actionStores[update.ExtensionId] = store;
            }

            int? resolvedTabKey = ResolveHostTabKeyLocked(update.TabKey, update.ChromiumTabId, update.TabUrl);
            if (update.ChromiumTabId.HasValue && resolvedTabKey.HasValue)
                _chromiumTabIdToHostKey[update.ChromiumTabId.Value] = resolvedTabKey.Value;

            MutableBadgeState target;
            if (resolvedTabKey.HasValue)
            {
                if (!store.PerTab.TryGetValue(resolvedTabKey.Value, out target!))
                {
                    target = new MutableBadgeState();
                    store.PerTab[resolvedTabKey.Value] = target;
                }
            }
            else if (update.ChromiumTabId.HasValue)
            {
                // Tab-scoped update for a tab we don't recognize (e.g. closed or extension popup) - ignore so it doesn't pollute global badge
                return;
            }
            else
            {
                target = store.Global;
            }

            switch (update.Kind)
            {
                case "badgeText":
                    target.Text = update.Text ?? string.Empty;
                    break;
                case "badgeBackgroundColor":
                    target.BackgroundColor = update.Color;
                    break;
                case "badgeTextColor":
                    target.TextColor = update.Color;
                    break;
                case "title":
                    target.Title = update.Title;
                    break;
                case "icon":
                    target.IconPath = update.IconPath;
                    break;
            }
        }

        ActionStateChanged?.Invoke(update.ExtensionId);
    }

    private int? ResolveHostTabKeyLocked(int? explicitTabKey, int? chromiumTabId, string? tabUrl)
    {
        if (explicitTabKey.HasValue)
            return explicitTabKey.Value;

        if (chromiumTabId.HasValue && _chromiumTabIdToHostKey.TryGetValue(chromiumTabId.Value, out var mapped))
            return mapped;

        if (!string.IsNullOrWhiteSpace(tabUrl))
        {
            if (_activeTab != null && UrlsRoughlyMatch(_activeTab.Url, tabUrl))
                return _activeTab.Key;

            foreach (var tab in _tabs)
            {
                if (UrlsRoughlyMatch(tab.Url, tabUrl))
                    return tab.Key;
            }

            if (_activeTab != null && HasSameHost(_activeTab.Url, tabUrl))
                return _activeTab.Key;

            int? hostMatchKey = null;
            int hostMatchCount = 0;
            foreach (var tab in _tabs)
            {
                if (HasSameHost(tab.Url, tabUrl))
                {
                    hostMatchKey = tab.Key;
                    hostMatchCount++;
                }
            }
            if (hostMatchCount == 1)
                return hostMatchKey;

            if (_tabs.Count == 1
                && _activeTab != null
                && (tabUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || tabUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                return _activeTab.Key;
            }
        }

        return null;
    }

    public static bool HasSameHost(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;

        if (Uri.TryCreate(a, UriKind.Absolute, out var ua)
            && Uri.TryCreate(b, UriKind.Absolute, out var ub)
            && !string.IsNullOrEmpty(ua.Host)
            && !string.IsNullOrEmpty(ub.Host))
        {
            return ua.Host.Equals(ub.Host, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool UrlsRoughlyMatch(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private string BuildStateJson()
    {
        return JsonSerializer.Serialize(new
        {
            rev = _revision,
            activeTab = _activeTab == null ? null : new { key = _activeTab.Key, url = _activeTab.Url, title = _activeTab.Title },
            tabs = _tabs.Select(t => new { key = t.Key, url = t.Url, title = t.Title, active = t.Active })
        });
    }

    private string BuildEventPayloadJson(string type, bool tabSwitched)
    {
        return JsonSerializer.Serialize(new
        {
            type,
            tabSwitched,
            rev = _revision,
            activeTab = _activeTab == null ? null : new { key = _activeTab.Key, url = _activeTab.Url, title = _activeTab.Title },
            tabs = _tabs.Select(t => new { key = t.Key, url = t.Url, title = t.Title, active = t.Active })
        });
    }

    private void BroadcastSse(string jsonPayload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"data: {jsonPayload}\n\n");
        List<Stream> snapshot;
        lock (_sseStreams)
        {
            if (_sseStreams.Count == 0)
                return;
            snapshot = [.. _sseStreams];
        }

        List<Stream>? dead = null;
        lock (_sseWriteLock)
        {
            foreach (var stream in snapshot)
            {
                try
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                catch
                {
                    dead ??= [];
                    dead.Add(stream);
                }
            }
        }

        if (dead != null)
        {
            lock (_sseStreams)
            {
                foreach (var s in dead)
                    _sseStreams.Remove(s);
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        bool keepOpenForSse = false;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var request = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
            if (request == null)
                return;

            string? origin = request.Headers.TryGetValue("origin", out var orig) ? orig : null;
            if (!IsAllowedOrigin(origin))
            {
                await WriteSimpleResponseAsync(stream, 403, "Forbidden", "{}", origin, ct).ConfigureAwait(false);
                return;
            }

            if (request.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await WriteCorsPreflightAsync(stream, origin, ct).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(request))
            {
                await WriteSimpleResponseAsync(stream, 401, "Unauthorized", "{}", origin, ct).ConfigureAwait(false);
                return;
            }

            if (request.Path.Equals("/state", StringComparison.Ordinal))
            {
                string stateJson;
                lock (_stateLock)
                    stateJson = BuildStateJson();

                await WriteSimpleResponseAsync(stream, 200, "OK", stateJson, origin, ct).ConfigureAwait(false);
                return;
            }

            if (request.Path.Equals("/events", StringComparison.Ordinal))
            {
                string initialEvent;
                lock (_stateLock)
                    initialEvent = BuildEventPayloadJson("state", false);

                string corsOrigin = string.IsNullOrEmpty(origin) ? "*" : origin;
                string headers =
                    $"HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: text/event-stream\r\n" +
                    $"Cache-Control: no-cache\r\n" +
                    $"Access-Control-Allow-Origin: {corsOrigin}\r\n" +
                    $"Connection: keep-alive\r\n\r\n" +
                    $"data: {initialEvent}\n\n";

                byte[] headerBytes = Encoding.UTF8.GetBytes(headers);
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                lock (_sseStreams)
                    _sseStreams.Add(stream);

                keepOpenForSse = true;

                // Block until the client disconnects or server shuts down
                var pingBuf = new byte[1];
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        int read = await stream.ReadAsync(pingBuf, ct).ConfigureAwait(false);
                        if (read == 0)
                            break;
                    }
                }
                catch { }
                finally
                {
                    lock (_sseStreams)
                        _sseStreams.Remove(stream);
                    keepOpenForSse = false;
                }

                return;
            }

            if (request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                && request.Path.Equals("/action", StringComparison.Ordinal))
            {
                HandleActionPost(request.Body);
                await WriteSimpleResponseAsync(stream, 200, "OK", "{}", origin, ct).ConfigureAwait(false);
                return;
            }

            await WriteSimpleResponseAsync(stream, 404, "Not Found", "{}", origin, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore malformed or dropped client connections
        }
        finally
        {
            if (!keepOpenForSse)
            {
                try { client.Dispose(); } catch { }
            }
        }
    }

    private void HandleActionPost(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string? extId = root.TryGetProperty("extId", out var extEl) ? extEl.GetString() : null;
            string? kind = root.TryGetProperty("kind", out var kindEl) ? kindEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(extId) || string.IsNullOrWhiteSpace(kind))
                return;

            int? tabKey = root.TryGetProperty("tabKey", out var tkEl) && tkEl.ValueKind == JsonValueKind.Number && tkEl.TryGetInt32(out var tk) ? tk : null;
            int? tabId = root.TryGetProperty("tabId", out var tidEl) && tidEl.ValueKind == JsonValueKind.Number && tidEl.TryGetInt32(out var tid) ? tid : null;
            string? tabUrl = root.TryGetProperty("tabUrl", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
            string? text = root.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String ? txtEl.GetString() : null;
            string? color = root.TryGetProperty("color", out var colEl) && colEl.ValueKind == JsonValueKind.String ? colEl.GetString() : null;
            string? title = root.TryGetProperty("title", out var ttlEl) && ttlEl.ValueKind == JsonValueKind.String ? ttlEl.GetString() : null;
            string? iconPath = root.TryGetProperty("iconPath", out var icEl) && icEl.ValueKind == JsonValueKind.String ? icEl.GetString() : null;

            ApplyActionUpdate(new ExtensionActionUpdate(extId, kind, tabKey, tabId, tabUrl, text, color, title, iconPath));
        }
        catch
        {
            // Ignore malformed action payloads
        }
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true;

        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("extension://", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAuthorized(HttpRequestData request)
    {
        if (request.Headers.TryGetValue("x-mundo-token", out var hdrToken)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hdrToken), Encoding.UTF8.GetBytes(Token)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(request.QueryToken)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.QueryToken), Encoding.UTF8.GetBytes(Token)))
        {
            return true;
        }

        return false;
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        string? QueryToken,
        Dictionary<string, string> Headers,
        string Body);

    private static async Task<HttpRequestData?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        const int MaxHeaderBytes = 16 * 1024;
        const int MaxBodyBytes = 64 * 1024;

        using var ms = new MemoryStream();
        var buf = new byte[2048];
        int headerEnd = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0)
                return null;

            ms.Write(buf, 0, n);
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            headerEnd = span.IndexOf("\r\n\r\n"u8);
            if (headerEnd >= 0)
                break;
        }

        if (headerEnd < 0)
            return null;

        string headerText = Encoding.UTF8.GetString(ms.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return null;

        string[] requestParts = lines[0].Split(' ');
        if (requestParts.Length < 2)
            return null;

        string method = requestParts[0];
        string rawTarget = requestParts[1];
        string path = rawTarget;
        string? queryToken = null;
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            string query = rawTarget[(qIdx + 1)..];
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part[..eq].Equals("token", StringComparison.OrdinalIgnoreCase))
                    queryToken = Uri.UnescapeDataString(part[(eq + 1)..]);
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
                continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out var clStr))
            int.TryParse(clStr, out contentLength);

        contentLength = Math.Clamp(contentLength, 0, MaxBodyBytes);
        int bodyStart = headerEnd + 4;
        int alreadyRead = (int)ms.Length - bodyStart;

        string body = string.Empty;
        if (contentLength > 0)
        {
            var bodyBytes = new byte[contentLength];
            int copied = Math.Min(alreadyRead, contentLength);
            if (copied > 0)
                Buffer.BlockCopy(ms.GetBuffer(), bodyStart, bodyBytes, 0, copied);

            while (copied < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
                if (n == 0)
                    break;
                copied += n;
            }

            body = Encoding.UTF8.GetString(bodyBytes, 0, copied);
        }

        return new HttpRequestData(method, path, queryToken, headers, body);
    }

    private static async Task WriteCorsPreflightAsync(NetworkStream stream, string? origin, CancellationToken ct)
    {
        string corsOrigin = string.IsNullOrEmpty(origin) ? "*" : origin;
        string resp =
            $"HTTP/1.1 204 No Content\r\n" +
            $"Access-Control-Allow-Origin: {corsOrigin}\r\n" +
            $"Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            $"Access-Control-Allow-Headers: Content-Type, X-Mundo-Token\r\n" +
            $"Access-Control-Max-Age: 600\r\n" +
            $"Content-Length: 0\r\n" +
            $"Connection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), ct).ConfigureAwait(false);
    }

    private static async Task WriteSimpleResponseAsync(NetworkStream stream, int statusCode, string reason, string jsonBody, string? origin, CancellationToken ct)
    {
        string corsOrigin = string.IsNullOrEmpty(origin) ? "*" : origin;
        byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        string header =
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: application/json\r\n" +
            $"Access-Control-Allow-Origin: {corsOrigin}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: close\r\n\r\n";

        byte[] headerBytes = Encoding.UTF8.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;

        lock (_sseStreams)
        {
            foreach (var s in _sseStreams)
            {
                try { s.Dispose(); } catch { }
            }
            _sseStreams.Clear();
        }

        _cts.Dispose();
    }
}
