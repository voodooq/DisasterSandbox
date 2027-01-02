using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Core.Simulation.Live;

/// <summary>
/// 纯 .NET 标准库轻量本地 HTTP 互动网关（默认关闭 LIVE_GATEWAY_ENABLED=0，默认绑定 127.0.0.1:18766）：
/// - 仅负责参数校验与鉴权，校验通过后压入 ConcurrentQueue 由主仿真帧消费，绝不在 HTTP 回调线程直改 SimulationEngine；
/// - 零新增第三方 NuGet 依赖，严格限制单请求体 <= 8 KB，兼容 Linux 纯 CPU 与 Windows。
/// </summary>
public sealed class LocalLiveEventGateway : IDisposable
{
    public const int MaxRequestBodyBytes = 8 * 1024;
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 18766;

    private readonly ConcurrentQueue<LiveGatewayQueuedCommand> _queue = new();
    private readonly HttpListener _listener = new();
    private readonly string _token;
    private readonly Func<string> _healthJsonProvider;
    private CancellationTokenSource? _cts;
    private Task? _listenLoop;
    private bool _started;
    private bool _disposed;

    public string Host { get; }
    public int Port { get; }
    public string ListeningPrefix => $"http://{Host}:{Port}/";
    public bool IsRunning => _started && !_disposed && _listener.IsListening;
    public int PendingCommandCount => _queue.Count;

    public LocalLiveEventGateway(
        string host = DefaultHost,
        int port = DefaultPort,
        string? authToken = null,
        Func<string>? healthJsonProvider = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim();
        Port = port > 0 ? port : DefaultPort;
        _token = (authToken ?? string.Empty).Trim();
        _healthJsonProvider = healthJsonProvider ?? (() => "{\"ok\":true,\"status\":\"running\"}");
    }

    public static bool ResolveEnabledFromEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    public static LocalLiveEventGateway? CreateFromEnvironment(Func<string>? healthJsonProvider = null)
    {
        if (!ResolveEnabledFromEnv(Environment.GetEnvironmentVariable("LIVE_GATEWAY_ENABLED")))
            return null;

        string host = Environment.GetEnvironmentVariable("LIVE_GATEWAY_HOST") ?? DefaultHost;
        int port = DefaultPort;
        string? portRaw = Environment.GetEnvironmentVariable("LIVE_GATEWAY_PORT");
        if (!string.IsNullOrWhiteSpace(portRaw) && int.TryParse(portRaw.Trim(), out int parsedPort) && parsedPort is >= 1 and <= 65535)
            port = parsedPort;

        string? token = Environment.GetEnvironmentVariable("LIVE_GATEWAY_TOKEN");
        return new LocalLiveEventGateway(host, port, token, healthJsonProvider);
    }

    public void Start()
    {
        if (_disposed || _started) return;
        _listener.Prefixes.Add(ListeningPrefix);
        _listener.Start();
        _cts = new CancellationTokenSource();
        _started = true;
        _listenLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public bool TryDequeueCommand(out LiveGatewayQueuedCommand? command) =>
        _queue.TryDequeue(out command);

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            if (_listener.IsListening)
                _listener.Stop();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException) { }
        try { _listenLoop?.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try { _listener.Close(); } catch (Exception) { }
        _cts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
            if (string.IsNullOrEmpty(path)) path = "/";

            if (req.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && path == "/health")
            {
                await WriteJsonAsync(res, 200, _healthJsonProvider()).ConfigureAwait(false);
                return;
            }

            if (!req.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(res, 404, "{\"ok\":false,\"error\":\"not_found\"}").ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/l1/event" && !string.IsNullOrEmpty(_token))
            {
                if (!VerifyTokenConstantTime(req.Headers["X-Live-Token"], _token))
                {
                    await WriteJsonAsync(res, 401, "{\"ok\":false,\"error\":\"unauthorized\"}").ConfigureAwait(false);
                    return;
                }
            }

            // 房主/管理员指令严格 fail-closed：未配置 LIVE_GATEWAY_TOKEN 时一律拒绝执行（403）
            if (path == "/api/v1/admin/command")
            {
                if (string.IsNullOrEmpty(_token))
                {
                    await WriteJsonAsync(res, 403, "{\"ok\":false,\"error\":\"admin_token_required\"}").ConfigureAwait(false);
                    return;
                }
                if (!VerifyTokenConstantTime(req.Headers["X-Live-Token"], _token))
                {
                    await WriteJsonAsync(res, 401, "{\"ok\":false,\"error\":\"unauthorized\"}").ConfigureAwait(false);
                    return;
                }
            }

            string? body = await ReadBodyWithLimitAsync(req).ConfigureAwait(false);
            if (body == null)
            {
                await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"body_too_large\"}").ConfigureAwait(false);
                return;
            }

            using var doc = ParseJsonSafe(body);
            if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_json\"}").ConfigureAwait(false);
                return;
            }

            var root = doc.RootElement;
            if (path == "/api/v1/l0/vote")
            {
                string viewerId = GetString(root, "viewerId");
                string category = GetString(root, "category");
                string option = GetString(root, "option");
                if (string.IsNullOrWhiteSpace(viewerId) || !NextRoundBallot.IsValidVote(category, option))
                {
                    await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_vote_payload\"}").ConfigureAwait(false);
                    return;
                }

                _queue.Enqueue(new LiveGatewayQueuedCommand(
                    LiveGatewayCommandKind.L0Vote, viewerId, GetString(root, "nickname"), category, option));
                await WriteJsonAsync(res, 202, "{\"ok\":true,\"queued\":true,\"kind\":\"l0_vote\"}").ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/l0/predict")
            {
                string viewerId = GetString(root, "viewerId");
                string pType = GetString(root, "type").Trim().ToLowerInvariant();
                int targetNpcId = GetInt(root, "targetNpcId", -1);
                bool validType = pType is "victory" or "win" or "outcome_victory"
                    or "defeat" or "lose" or "outcome_defeat"
                    or "survivor" or "npc" or "survivor_npc";
                bool validTarget = pType is not ("survivor" or "npc" or "survivor_npc") || targetNpcId >= 0;
                if (string.IsNullOrWhiteSpace(viewerId) || !validType || !validTarget)
                {
                    await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_predict_payload\"}").ConfigureAwait(false);
                    return;
                }

                _queue.Enqueue(new LiveGatewayQueuedCommand(
                    LiveGatewayCommandKind.L0Predict, viewerId, GetString(root, "nickname"), pType, string.Empty, targetNpcId));
                await WriteJsonAsync(res, 202, "{\"ok\":true,\"queued\":true,\"kind\":\"l0_predict\"}").ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/l1/event")
            {
                string eventId = GetString(root, "eventId");
                string eventType = GetString(root, "eventType");
                if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventType))
                {
                    await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_l1_payload\"}").ConfigureAwait(false);
                    return;
                }

                _queue.Enqueue(new LiveGatewayQueuedCommand(
                    LiveGatewayCommandKind.L1Event,
                    GetString(root, "viewerId"),
                    GetString(root, "nickname"),
                    eventType,
                    GetString(root, "tip"),
                    GetInt(root, "targetNpcId", -1),
                    eventId));
                await WriteJsonAsync(res, 202, "{\"ok\":true,\"queued\":true,\"kind\":\"l1_event\"}").ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/l0/focus")
            {
                string viewerId = GetString(root, "viewerId");
                string targetName = GetString(root, "targetName").Trim();
                int targetNpcId = GetInt(root, "targetNpcId", -1);
                if (targetName.Length > 24)
                    targetName = targetName[..24];
                if (string.IsNullOrWhiteSpace(viewerId) || (string.IsNullOrWhiteSpace(targetName) && targetNpcId < 0))
                {
                    await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_focus_payload\"}").ConfigureAwait(false);
                    return;
                }

                _queue.Enqueue(new LiveGatewayQueuedCommand(
                    LiveGatewayCommandKind.L0Focus,
                    viewerId,
                    GetString(root, "nickname"),
                    "focus",
                    targetName,
                    targetNpcId));
                await WriteJsonAsync(res, 202, "{\"ok\":true,\"queued\":true,\"kind\":\"l0_focus\"}").ConfigureAwait(false);
                return;
            }

            if (path == "/api/v1/admin/command")
            {
                string action = GetString(root, "action").Trim().ToLowerInvariant();
                string value = GetString(root, "value").Trim();
                if (value.Length > 80)
                    value = value[..80];

                bool validAction = action switch
                {
                    "cam" => value.ToLowerInvariant() is "overview" or "resume" or "pause" or "pov" or "helipad",
                    "say" => !string.IsNullOrWhiteSpace(value),
                    "next" => string.IsNullOrEmpty(value) || value.ToLowerInvariant() is "mixed" or "natural" or "kaiju" or "other",
                    "disaster" => value.ToLowerInvariant() is "mixed" or "natural" or "kaiju" or "other",
                    _ => false
                };

                if (!validAction)
                {
                    await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"invalid_admin_payload\"}").ConfigureAwait(false);
                    return;
                }

                _queue.Enqueue(new LiveGatewayQueuedCommand(
                    LiveGatewayCommandKind.AdminCommand,
                    GetString(root, "viewerId"),
                    GetString(root, "nickname"),
                    action,
                    value,
                    GetInt(root, "targetNpcId", -1),
                    GetString(root, "eventId")));
                await WriteJsonAsync(res, 202, "{\"ok\":true,\"queued\":true,\"kind\":\"admin_command\"}").ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(res, 404, "{\"ok\":false,\"error\":\"not_found\"}").ConfigureAwait(false);
        }
        catch (Exception)
        {
            try { await WriteJsonAsync(res, 400, "{\"ok\":false,\"error\":\"bad_request\"}").ConfigureAwait(false); } catch { }
        }
        finally
        {
            try { res.Close(); } catch { }
        }
    }

    private static async Task<string?> ReadBodyWithLimitAsync(HttpListenerRequest req)
    {
        if (req.ContentLength64 > MaxRequestBodyBytes)
            return null;
        using var ms = new MemoryStream();
        byte[] buf = new byte[1024];
        int total = 0;
        while (true)
        {
            int read = await req.InputStream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaxRequestBodyBytes) return null;
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static JsonDocument? ParseJsonSafe(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static string GetString(JsonElement root, string name)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static int GetInt(JsonElement root, string name, int fallback)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.TryGetInt32(out int val))
                return val;
        }
        return fallback;
    }

    private static bool VerifyTokenConstantTime(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected))
            return false;
        byte[] a = Encoding.UTF8.GetBytes(provided.Trim());
        byte[] b = Encoding.UTF8.GetBytes(expected);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, string json)
    {
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        byte[] data = Encoding.UTF8.GetBytes(json);
        res.ContentLength64 = data.Length;
        await res.OutputStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
    }
}
