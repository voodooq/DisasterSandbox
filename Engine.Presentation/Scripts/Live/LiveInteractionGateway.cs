using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;

namespace Engine.Presentation.Live;

public sealed class LiveGatewayEnvelope
{
	public string ViewerId { get; set; } = string.Empty;
	public string Nickname { get; set; } = string.Empty;
	public string Cmd { get; set; } = string.Empty;
	public string GiftSide { get; set; } = string.Empty;     // blue / red
	public string GiftTier { get; set; } = string.Empty;     // small / medium / high / title
	public string ControlAction { get; set; } = string.Empty; // resume_director / pause_director / overview / restart_run
}

/// <summary>
/// P3 本地 HTTP 互动网关（严格监听 127.0.0.1:18765）：
/// - 支持可选轻量 Token 校验（环境变量 LIVE_GATEWAY_TOKEN，留空时默认免密方便本地双击测试）；
/// - 完整处理 OPTIONS 预检并附加 Access-Control-Allow-Origin: *，确保 file:// 双击打开 LiveTestPanel.html 零报错通信；
/// - 支持 GET /panel 直接返回遥控台网页、GET /state 查询态势、GET /health 探测状态、POST /cmd 入队白名单指令；
/// - 所有指令仅入队 ConcurrentQueue，由 Godot 主线程 _Process 安全消费，严禁跨线程直接改仿真状态或 UI。
/// </summary>
public sealed class LiveInteractionGateway : IDisposable
{
	public const int DefaultPort = 18765;
	public const string DefaultPrefix = "http://127.0.0.1:18765/";

	private readonly ConcurrentQueue<LiveGatewayEnvelope> _inbox = new();
	private readonly HttpListener _listener = new();
	private readonly CancellationTokenSource _cts = new();
	private readonly string _panelHtmlPath;
	private string _stateJsonCache = "{\"status\":\"init\"}";
	private string _token;
	private bool _started;

	public int Port => DefaultPort;
	public string Token => _token;
	public bool IsRunning => _started && _listener.IsListening;
	public int PendingCount => _inbox.Count;

	public LiveInteractionGateway(string panelHtmlPath, string? token = null)
	{
		_panelHtmlPath = panelHtmlPath;
		_token = (token ?? System.Environment.GetEnvironmentVariable("LIVE_GATEWAY_TOKEN") ?? string.Empty).Trim();
	}

	public void SetToken(string? token) => _token = (token ?? string.Empty).Trim();

	public void UpdateStateSnapshotJson(string json)
	{
		if (!string.IsNullOrWhiteSpace(json))
			Volatile.Write(ref _stateJsonCache, json);
	}

	public bool TryDequeueCommand(out LiveGatewayEnvelope? envelope) => _inbox.TryDequeue(out envelope);

	public bool Start()
	{
		if (_started) return true;
		try
		{
			_listener.Prefixes.Add(DefaultPrefix);
			_listener.Start();
			_started = true;
			_ = Task.Run(() => AcceptLoopAsync(_cts.Token));
			GD.Print($"[LiveInteractionGateway] 本地互动网关已启动: {DefaultPrefix}panel（Token校验={(string.IsNullOrEmpty(_token) ? "关闭/免密" : "已启用")}）");
			return true;
		}
		catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException or PlatformNotSupportedException)
		{
			GD.PushWarning($"[LiveInteractionGateway] 启动 {DefaultPrefix} 失败（可能端口被占用）：{ex.Message}");
			return false;
		}
	}

	private async Task AcceptLoopAsync(CancellationToken ct)
	{
		while (!ct.IsCancellationRequested && _listener.IsListening)
		{
			HttpListenerContext ctx;
			try
			{
				ctx = await _listener.GetContextAsync().ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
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
			AddCorsHeaders(res);
			if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
			{
				res.StatusCode = (int)HttpStatusCode.NoContent;
				res.Close();
				return;
			}

			string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
			if (path is "" or "/health")
			{
				string body = JsonSerializer.Serialize(new
				{
					ok = true,
					port = DefaultPort,
					tokenRequired = !string.IsNullOrEmpty(_token),
					pending = _inbox.Count
				});
				await WriteTextAsync(res, 200, "application/json; charset=utf-8", body);
				return;
			}

			if (path == "/panel")
			{
				string? resolvedPanel = ResolvePanelFilePath();
				if (resolvedPanel != null)
				{
					string html = await File.ReadAllTextAsync(resolvedPanel, Encoding.UTF8);
					await WriteTextAsync(res, 200, "text/html; charset=utf-8", html);
				}
				else
				{
					await WriteTextAsync(res, 404, "text/plain; charset=utf-8", $"LiveTestPanel.html 未找到 (checked: {_panelHtmlPath})");
				}
				return;
			}

			if (!IsAuthorized(req))
			{
				await WriteTextAsync(res, 401, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"invalid_token\"}");
				return;
			}

			if (path == "/state" && string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
			{
				string json = Volatile.Read(ref _stateJsonCache);
				await WriteTextAsync(res, 200, "application/json; charset=utf-8", json);
				return;
			}

			if (path == "/cmd" && string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
			{
				using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
				string body = await sr.ReadToEndAsync();
				if (body.Length > 4096)
				{
					await WriteTextAsync(res, 413, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"payload_too_large\"}");
					return;
				}

				var env = ParseEnvelopeSafe(body);
				if (env == null)
				{
					await WriteTextAsync(res, 400, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"bad_json\"}");
					return;
				}

				_inbox.Enqueue(env);
				string ack = JsonSerializer.Serialize(new { ok = true, queued = true, pending = _inbox.Count });
				await WriteTextAsync(res, 200, "application/json; charset=utf-8", ack);
				return;
			}

			await WriteTextAsync(res, 404, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"not_found\"}");
		}
		catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException or JsonException)
		{
			try { res.StatusCode = 500; res.Close(); } catch { }
		}
	}

	public static LiveGatewayEnvelope? ParseEnvelopeSafe(string json)
	{
		if (string.IsNullOrWhiteSpace(json)) return null;
		try
		{
			using var doc = JsonDocument.Parse(json);
			var root = doc.RootElement;
			if (root.ValueKind != JsonValueKind.Object) return null;

			static string Str(JsonElement r, string name, int maxLen = 40)
			{
				if (!r.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
					return string.Empty;
				string s = (el.GetString() ?? string.Empty).Trim();
				return s.Length > maxLen ? s[..maxLen] : s;
			}

			string viewerId = Str(root, "viewerId", 32);
			if (string.IsNullOrWhiteSpace(viewerId)) viewerId = "local_tester";

			return new LiveGatewayEnvelope
			{
				ViewerId = viewerId,
				Nickname = Str(root, "nickname", 24),
				Cmd = Str(root, "cmd", 16),
				GiftSide = Str(root, "side", 8),
				GiftTier = Str(root, "giftTier", 12),
				ControlAction = Str(root, "controlAction", 24)
			};
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private bool IsAuthorized(HttpListenerRequest req)
	{
		if (string.IsNullOrEmpty(_token)) return true;
		string header = (req.Headers["X-Live-Token"] ?? string.Empty).Trim();
		if (string.Equals(header, _token, StringComparison.Ordinal)) return true;
		string query = (req.QueryString["token"] ?? string.Empty).Trim();
		return string.Equals(query, _token, StringComparison.Ordinal);
	}

	private string? ResolvePanelFilePath()
	{
		if (!string.IsNullOrWhiteSpace(_panelHtmlPath) && File.Exists(_panelHtmlPath))
			return _panelHtmlPath;

		try
		{
			string exeDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? string.Empty;
			string inExeDir = Path.Combine(exeDir, "LiveTestPanel.html");
			if (!string.IsNullOrEmpty(exeDir) && File.Exists(inExeDir))
				return inExeDir;
		}
		catch { }

		string inCwd = Path.Combine(Directory.GetCurrentDirectory(), "LiveTestPanel.html");
		if (File.Exists(inCwd))
			return inCwd;

		string inBase = Path.Combine(AppContext.BaseDirectory, "LiveTestPanel.html");
		if (File.Exists(inBase))
			return inBase;

		return null;
	}

	private static void AddCorsHeaders(HttpListenerResponse res)
	{
		res.Headers["Access-Control-Allow-Origin"] = "*";
		res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
		res.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-Live-Token";
	}

	private static async Task WriteTextAsync(HttpListenerResponse res, int statusCode, string contentType, string body)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(body);
		res.StatusCode = statusCode;
		res.ContentType = contentType;
		res.ContentLength64 = bytes.Length;
		await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
		res.Close();
	}

	public void Dispose()
	{
		try { _cts.Cancel(); } catch { }
		try { _listener.Stop(); _listener.Close(); } catch { }
		_cts.Dispose();
	}
}
