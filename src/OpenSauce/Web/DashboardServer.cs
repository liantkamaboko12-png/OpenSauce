using System.Net;
using System.Text;
using System.Text.Json;
using OpenSauce.Configuration;
using OpenSauce.Localization;
using OpenSauce.Runtime;

namespace OpenSauce.Web;

public sealed class DashboardServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Supervisor _supervisor;
    private readonly ActiveConfigStore? _activeConfigStore;
    private string _configPath;
    private readonly LocaleText _text;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _serverTask;
    private readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public DashboardServer(
        int port,
        string configPath,
        Supervisor supervisor,
        string locale,
        ActiveConfigStore? activeConfigStore = null)
    {
        _configPath = Path.GetFullPath(configPath);
        _supervisor = supervisor;
        _activeConfigStore = activeConfigStore;
        _text = Locale.Text(locale);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public Task StartAsync()
    {
        _listener.Start();
        _serverTask = Task.Run(() => ServeAsync(_shutdown.Token));
        Console.WriteLine($"Dashboard listening at http://127.0.0.1:{new Uri(_listener.Prefixes.First()).Port}/");
        return Task.CompletedTask;
    }

    private async Task ServeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync().WaitAsync(token);
                _ = Task.Run(() => HandleAsync(context), token);
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) when (token.IsCancellationRequested) { break; }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var request = context.Request;
            var response = context.Response;
            var path = request.Url?.AbsolutePath.TrimEnd('/') ?? "/";
            if (path == "") path = "/";

            if (request.HttpMethod == "GET" && path == "/")
            {
                await WriteAsync(response, 200, "text/html; charset=utf-8", LocalizeDashboard());
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/status")
            {
                await WriteJsonAsync(response, 200, _supervisor.GetStatus());
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/daemon")
            {
                await WriteJsonAsync(response, 200, new { managed = _activeConfigStore is not null });
                return;
            }
            if (request.HttpMethod == "POST" && path == "/api/daemon/stop")
            {
                if (_activeConfigStore is null)
                {
                    await WriteJsonAsync(response, 400, new { ok = false, error = "Not a managed daemon." });
                    return;
                }
                await WriteJsonAsync(response, 200, new { ok = true });
                _supervisor.RequestShutdown("daemon-stop");
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/config")
            {
                var content = File.Exists(_configPath) ? await File.ReadAllTextAsync(_configPath) : "";
                await WriteAsync(response, 200, "text/plain; charset=utf-8", content);
                return;
            }
            if (request.HttpMethod == "PUT" && path == "/api/config")
            {
                var body = await ReadBodyAsync(request);
                string? tempPath = null;
                try
                {
                    ToshilConfig config;
                    if (_activeConfigStore is not null)
                    {
                        var sourcePath = request.QueryString["source"]
                            ?? _activeConfigStore.Current?.SourcePath
                            ?? _configPath;
                        var extension = request.QueryString["format"]
                            ?? Path.GetExtension(sourcePath);
                        var activeConfig = await _activeConfigStore.SaveAsync(body, extension, sourcePath);
                        config = activeConfig.Config;
                        _configPath = activeConfig.StoredPath;
                        await _supervisor.ReloadAsync(config, activeConfig.SourcePath);
                    }
                    else
                    {
                        tempPath = _configPath + ".dashboard.tmp";
                        config = await ToshilConfig.LoadSourceAsync(body, _configPath);
                        await File.WriteAllTextAsync(tempPath, body);
                        File.Move(tempPath, _configPath, overwrite: true);
                        await _supervisor.ReloadAsync(config, _configPath);
                    }
                    await WriteJsonAsync(response, 200, new { ok = true, services = config.Services.Count });
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(response, 400, new { ok = false, error = ex.Message });
                }
                finally
                {
                    if (tempPath is not null && File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                return;
            }
            if (request.HttpMethod == "GET" && path == "/api/logs")
            {
                var service = request.QueryString["service"];
                var limitText = request.QueryString["limit"];
                var limit = int.TryParse(limitText, out var parsed) ? parsed : 200;
                await WriteJsonAsync(response, 200, _supervisor.GetLogs(service, limit));
                return;
            }
            if (request.HttpMethod == "POST" && path.StartsWith("/api/services/", StringComparison.Ordinal))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4)
                {
                    var name = Uri.UnescapeDataString(parts[2]);
                    var action = parts[3];
                    try
                    {
                        if (action == "stop") await _supervisor.StopServiceAsync(name);
                        else if (action == "start") await _supervisor.StartServiceAsync(name);
                        else if (action == "restart") await _supervisor.RestartServiceAsync(name);
                        else throw new InvalidOperationException("Unknown action.");
                        await WriteJsonAsync(response, 200, new { ok = true });
                    }
                    catch (Exception ex)
                    {
                        await WriteJsonAsync(response, 400, new { ok = false, error = ex.Message });
                    }
                    return;
                }
            }
            if (request.HttpMethod == "DELETE" && path.StartsWith("/api/services/", StringComparison.Ordinal))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3)
                {
                    var name = Uri.UnescapeDataString(parts[2]);
                    try
                    {
                        await _supervisor.RemoveServiceAsync(name);
                        await WriteJsonAsync(response, 200, new { ok = true });
                    }
                    catch (Exception ex)
                    {
                        await WriteJsonAsync(response, 400, new { ok = false, error = ex.Message });
                    }
                    return;
                }
            }
            await WriteJsonAsync(response, 404, new { ok = false, error = "Not found" });
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(context.Response, 500, new { ok = false, error = ex.Message });
            }
            catch { }
        }
    }

    private async Task<string> ReadBodyAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
        return await reader.ReadToEndAsync();
    }

    private async Task WriteJsonAsync<T>(HttpListenerResponse response, int status, T value)
    {
        var json = JsonSerializer.Serialize(value, _json);
        await WriteAsync(response, status, "application/json; charset=utf-8", json);
    }

    private static async Task WriteAsync(
        HttpListenerResponse response,
        int status,
        string contentType,
        string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private string LocalizeDashboard()
    {
        return DashboardHtml
            .Replace("__LANG__", _text.Code == "ja" ? "ja" : "en")
            .Replace("__SERVICES__", _text.Services)
            .Replace("__MANIFEST__", _text.Manifest)
            .Replace("__LOGS__", _text.Logs)
            .Replace("__START__", _text.Start)
            .Replace("__RESTART__", _text.Restart)
            .Replace("__STOP__", _text.Stop)
            .Replace("__REFRESH__", _text.Refresh)
            .Replace("__SAVE__", _text.Save)
            .Replace("__ALL_SERVICES__", _text.AllServices)
            .Replace("__TARGET__", _text.Target)
            .Replace("__PID__", _text.Pid)
            .Replace("__ATTEMPT__", _text.Attempt)
            .Replace("__FAILURES__", _text.Failures)
            .Replace("__HEALTH__", _text.Health)
            .Replace("__HEALTHY__", _text.Healthy)
            .Replace("__UNHEALTHY__", _text.Unhealthy)
            .Replace("__UNMONITORED__", _text.Unmonitored)
            .Replace("__SAVED__", _text.Saved)
            .Replace("__START_REQUESTED__", _text.StartRequested)
            .Replace("__RESTART_REQUESTED__", _text.RestartRequested)
            .Replace("__STOP_REQUESTED__", _text.StopRequested);
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();
        _listener.Close();
        if (_serverTask is not null)
        {
            try { await _serverTask; } catch { }
        }
        _shutdown.Dispose();
    }

    private const string DashboardHtml = """
<!doctype html>
<html lang="__LANG__">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width,initial-scale=1">
  <title>OpenSauce</title>
  <style>
    :root { color-scheme: dark; --bg:#111827; --panel:#1f2937; --line:#374151; --text:#e5e7eb; --muted:#9ca3af; --green:#34d399; --red:#f87171; --amber:#fbbf24; }
    * { box-sizing:border-box } body { margin:0; background:var(--bg); color:var(--text); font:14px system-ui,sans-serif }
    header { display:flex; align-items:center; justify-content:space-between; padding:16px 22px; border-bottom:1px solid var(--line) }
    h1,h2,h3 { margin:0 } main { display:grid; grid-template-columns:minmax(320px,1fr) minmax(420px,1.2fr); gap:16px; padding:16px }
    .panel { background:var(--panel); border:1px solid var(--line); border-radius:10px; padding:14px }
    .toolbar { display:flex; gap:8px; align-items:center } button { border:1px solid var(--line); border-radius:6px; background:#374151; color:white; padding:7px 10px; cursor:pointer }
    button:hover { filter:brightness(1.12) } button.danger { border-color:#7f1d1d } button.primary { background:#065f46 }
    #services { display:grid; gap:10px; margin-top:12px } .service { border:1px solid var(--line); border-radius:8px; padding:12px }
    .service-head { display:flex; justify-content:space-between; gap:10px } .actions { display:flex; gap:6px }
    .meta { color:var(--muted); margin-top:8px; line-height:1.7 } .dot { display:inline-block; width:8px; height:8px; border-radius:50%; margin-right:7px }
    .dot.running { background:var(--green) } .dot.stopped { background:var(--muted) } .dot.failed { background:var(--red) } .dot.unmonitored { background:var(--amber) }
    textarea { width:100%; height:430px; resize:vertical; border:1px solid var(--line); border-radius:7px; background:#111827; color:#d1d5db; padding:12px; font:13px ui-monospace,SFMono-Regular,Menlo,monospace }
    #logs { height:260px; overflow:auto; white-space:pre-wrap; background:#111827; border-radius:7px; padding:10px; margin-top:10px; color:#d1d5db; font:12px ui-monospace,SFMono-Regular,Menlo,monospace }
    #message { color:var(--amber); min-height:20px } @media (max-width:900px) { main { grid-template-columns:1fr } }
  </style>
</head>
<body>
  <header><h1>OpenSauce</h1><div id="message"></div></header>
  <main>
    <section class="panel">
      <h2>__SERVICES__</h2>
      <div id="services"></div>
    </section>
    <section class="panel">
      <div class="toolbar"><h2>__MANIFEST__</h2><button class="primary" onclick="saveConfig()">__SAVE__</button></div>
      <p id="config-path"></p>
      <textarea id="config" spellcheck="false"></textarea>
      <div class="toolbar" style="margin-top:12px"><h3>__LOGS__</h3><button onclick="loadLogs()">__REFRESH__</button><select id="log-service" onchange="loadLogs()"><option value="">__ALL_SERVICES__</option></select></div>
      <div id="logs"></div>
    </section>
  </main>
  <script>
    const message = text => { document.querySelector('#message').textContent = text };
    async function api(url, options) {
      const response = await fetch(url, options);
      const type = response.headers.get('content-type') || '';
      const body = type.includes('json') ? await response.json() : await response.text();
      if (!response.ok) throw new Error(body.error || body);
      return body;
    }
    async function loadStatus() {
      try {
        const services = await api('/api/status');
        document.querySelector('#services').innerHTML = services.map(s => `
          <article class="service">
            <div class="service-head">
              <strong><span class="dot ${s.running ? s.healthy === null ? 'unmonitored' : s.healthy ? 'running' : 'failed' : 'stopped'}"></span>${escapeHtml(s.name)}</strong>
              <div class="actions">
                <button onclick="control('${encodeURIComponent(s.name)}','start')">__START__</button>
                <button onclick="control('${encodeURIComponent(s.name)}','restart')">__RESTART__</button>
                <button class="danger" onclick="control('${encodeURIComponent(s.name)}','stop')">__STOP__</button>
              </div>
            </div>
            <div class="meta">__TARGET__: ${s.desiredState} · __PID__: ${s.pid ?? '-'} · __HEALTH__: ${s.healthy === null ? '__UNMONITORED__' : s.healthy ? '__HEALTHY__' : '__UNHEALTHY__'} · __ATTEMPT__: ${s.attempt} · __FAILURES__: ${s.failures}<br>${escapeHtml(s.lastEvent)}</div>
          </article>`).join('');
        const select = document.querySelector('#log-service');
        const current = select.value;
        select.innerHTML = '<option value="">__ALL_SERVICES__</option>' + services.map(s => `<option value="${escapeHtml(s.name)}">${escapeHtml(s.name)}</option>`).join('');
        select.value = current;
      } catch (error) { message(error.message); }
    }
    async function control(name, action) {
      try {
        await api(`/api/services/${name}/${action}`, {method:'POST'});
        const actionMessages = {start:'__START_REQUESTED__', restart:'__RESTART_REQUESTED__', stop:'__STOP_REQUESTED__'};
        message(actionMessages[action] || action);
        await loadStatus(); await loadLogs();
      }
      catch (error) { message(error.message); }
    }
    async function loadConfig() {
      try { document.querySelector('#config').value = await api('/api/config'); }
      catch (error) { message(error.message); }
    }
    async function saveConfig() {
      try {
        const body = document.querySelector('#config').value;
        const result = await api('/api/config', {method:'PUT',headers:{'content-type':'text/plain'},body});
        message(`__SAVED__: ${result.services}`);
        await loadStatus(); await loadLogs();
      } catch (error) { message(error.message); }
    }
    async function loadLogs() {
      try {
        const service = document.querySelector('#log-service').value;
        const logs = await api('/api/logs?limit=300&service=' + encodeURIComponent(service));
        document.querySelector('#logs').textContent = logs.map(entry =>
          `${entry.timestamp} ${entry.service ?? 'opensauce'}${entry.stream === 'stderr' ? ' [stderr]' : ''}: ${entry.message}`
        ).join('\n');
        const box = document.querySelector('#logs'); box.scrollTop = box.scrollHeight;
      } catch (error) { message(error.message); }
    }
    function escapeHtml(value) {
      const node = document.createElement('span'); node.textContent = value ?? ''; return node.innerHTML;
    }
    loadConfig(); loadStatus(); loadLogs();
    setInterval(loadStatus, 2000); setInterval(loadLogs, 3000);
  </script>
</body>
</html>
""";
}
