using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenSauce.Configuration;

namespace OpenSauce.Runtime;

public sealed class Supervisor : IAsyncDisposable
{
    private ToshilConfig _config;
    private string _configPath;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentBag<Task> _workers = [];
    private readonly ConcurrentDictionary<string, ServiceRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<LogEntry> _logs = new();
    private volatile bool _started;
    private FileStream? _lock;

    public Supervisor(ToshilConfig config, string configPath)
    {
        _config = config;
        _configPath = configPath;
        foreach (var service in config.Services)
            _runtimes[service.Name] = new ServiceRuntime(service);
    }

    public IReadOnlyCollection<ServiceStatus> GetStatus() =>
        _runtimes.Values
            .Select(runtime => new ServiceStatus(
                runtime.Service.Name,
                runtime.DesiredRunning ? "running" : "stopped",
                runtime.Process?.HasExited == false,
                runtime.Process is { } process ? process.Id : null,
                runtime.Attempt,
                runtime.Failures,
                runtime.Healthy,
                runtime.LastEvent))
            .OrderBy(status => status.Name, StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<LogEntry> GetLogs(string? service = null, int limit = 200)
    {
        var count = Math.Clamp(limit, 1, 1000);
        return _logs
            .Where(entry => service is null || entry.Service == service)
            .Reverse()
            .Take(count)
            .Reverse()
            .ToArray();
    }

    public async Task StopServiceAsync(string name)
    {
        if (!_runtimes.TryGetValue(name, out var runtime))
            throw new KeyNotFoundException($"Unknown service: {name}");

        runtime.DesiredRunning = false;
        runtime.Cancellation.Cancel();
        runtime.LastEvent = "Stop requested";
        AddLog(name, "Stop requested.");

        if (runtime.Worker is { } worker)
            await worker;
    }

    public Task StartServiceAsync(string name)
    {
        if (!_runtimes.TryGetValue(name, out var runtime))
            throw new KeyNotFoundException($"Unknown service: {name}");
        if (runtime.DesiredRunning && runtime.Worker is { IsCompleted: false })
            return Task.CompletedTask;

        runtime.Cancellation.Dispose();
        runtime.DesiredRunning = true;
        runtime.Cancellation = new CancellationTokenSource();
        runtime.LastEvent = "Start requested";
        AddLog(name, "Start requested.");
        if (_started)
            StartWorker(runtime);
        return Task.CompletedTask;
    }

    public async Task RestartServiceAsync(string name)
    {
        await StopServiceAsync(name);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        await StartServiceAsync(name);
    }

    public async Task RemoveServiceAsync(string name)
    {
        if (!_runtimes.TryGetValue(name, out var runtime))
            throw new KeyNotFoundException($"Unknown service: {name}");

        await StopServiceAsync(name);
        if (!_runtimes.TryRemove(name, out _))
            throw new InvalidOperationException($"Unable to remove service: {name}");
        runtime.Cancellation.Dispose();
        AddLog(null, $"Service removed: {name}");
    }

    public async Task ReloadAsync(ToshilConfig config, string? configPath = null)
    {
        _config = config;
        if (configPath is not null)
            _configPath = Path.GetFullPath(configPath);
        var replacements = config.Services.ToDictionary(service => service.Name, StringComparer.Ordinal);
        foreach (var existing in _runtimes.Values.ToArray())
        {
            if (!replacements.Remove(existing.Service.Name, out var replacement))
            {
                await StopServiceAsync(existing.Service.Name);
                _runtimes.TryRemove(existing.Service.Name, out _);
                continue;
            }

            if (AreEquivalent(existing.Service, replacement))
                continue;

            var wasRunning = existing.DesiredRunning;
            if (wasRunning)
                await StopServiceAsync(existing.Service.Name);
            existing.Service = replacement;
            existing.LastEvent = "Configuration reloaded";
            if (wasRunning)
                await StartServiceAsync(existing.Service.Name);
        }

        foreach (var service in replacements.Values)
        {
            var runtime = new ServiceRuntime(service);
            if (_runtimes.TryAdd(service.Name, runtime) && _started)
                await StartServiceAsync(service.Name);
        }
        AddLog(null, $"Configuration reloaded: {config.Services.Count} service(s).");
    }

    public async Task RunAsync(
        Func<Task>? onReady = null,
        bool keepAliveWhenIdle = false,
        int? dashboardPort = null)
    {
        var stateDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local",
            "state",
            "opensauce");
        Directory.CreateDirectory(stateDir);
        var lockPath = Path.Combine(stateDir, "supervisor.lock");
        var lockInfoPath = lockPath + ".info";
        var existingDetails = ReadExistingLockDetails(lockInfoPath);
        try
        {
            _lock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException(
                $"Another OpenSauce supervisor is already running{existingDetails}.");
        }
        WriteLockDetails(lockInfoPath, dashboardPort);

        Console.CancelKeyPress += OnCancelKeyPress;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        using var sigtermRegistration = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                RequestShutdown("SIGTERM");
            });
        try
        {
            AddLog(null, $"Starting supervisor for {_config.Services.Count} service(s). Config: {_configPath}");
            _started = true;
            foreach (var runtime in _runtimes.Values)
                StartWorker(runtime);
            if (onReady is not null)
                await onReady();
            if (keepAliveWhenIdle)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, _shutdown.Token); }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
            }
            await Task.WhenAll(_workers.ToArray());
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }
    }

    private void StartWorker(ServiceRuntime runtime)
    {
        var worker = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                _shutdown.Token,
                runtime.Cancellation.Token);
            await RunServiceAsync(runtime, linked.Token);
        });
        runtime.Worker = worker;
        _workers.Add(worker);
    }

    private static bool AreEquivalent(ServiceConfig first, ServiceConfig second) =>
        first.Name == second.Name
        && first.Command == second.Command
        && first.Port == second.Port
        && first.Restart == second.Restart
        && first.HealthPath == second.HealthPath
        && first.ReadyTimeout == second.ReadyTimeout
        && first.HealthInterval == second.HealthInterval
        && first.HealthFailures == second.HealthFailures
        && first.StopGracePeriod == second.StopGracePeriod
        && first.WorkingDirectory == second.WorkingDirectory
        && first.Environment.Count == second.Environment.Count
        && first.Environment.All(pair =>
            second.Environment.TryGetValue(pair.Key, out var value) && pair.Value == value);

    private async Task RunServiceAsync(ServiceRuntime runtime, CancellationToken token)
    {
        var service = runtime.Service;
        while (!token.IsCancellationRequested && runtime.DesiredRunning)
        {
            Process? process = null;
            try
            {
                process = StartProcess(service, runtime);
                runtime.Process = process;
                runtime.Attempt++;
                runtime.LastEvent = "Running";
                AddLog(service.Name, $"started (pid={process.Id}, attempt={runtime.Attempt}).");

                if (service.HealthPath is not null)
                {
                    var ready = await WaitUntilReadyAsync(service, process, token);
                    if (!ready)
                    {
                        runtime.Failures++;
                        runtime.LastEvent = "Readiness timeout";
                        AddLog(service.Name, "readiness timeout; stopping process.");
                        await StopProcessAsync(process, service.StopGracePeriod);
                        if (service.Restart == "never" || !runtime.DesiredRunning) return;
                        await DelayBeforeRestartAsync(runtime.Failures, token, service.Name);
                        continue;
                    }
                    runtime.Healthy = true;
                    runtime.LastEvent = "Ready";
                    AddLog(service.Name, "ready.");
                }
                else
                {
                    runtime.Healthy = null;
                }

                var exitTask = process.WaitForExitAsync(token);
                var result = service.HealthPath is null
                    ? await WaitForExitAsync(exitTask, token)
                    : await MonitorHealthAndExitAsync(service, process, exitTask, runtime, token);

                if (result == MonitorResult.Cancelled) break;
                if (result == MonitorResult.Unhealthy)
                {
                    runtime.Failures++;
                    runtime.Healthy = false;
                    runtime.LastEvent = "Health check failed";
                    AddLog(service.Name, "health check failed repeatedly; restarting.");
                    await StopProcessAsync(process, service.StopGracePeriod);
                }
                else
                {
                    var exitCode = process.ExitCode;
                    runtime.Healthy = service.HealthPath is null ? null : false;
                    runtime.LastEvent = $"Exited ({exitCode})";
                    AddLog(service.Name, $"exited with code {exitCode}.");
                    if (exitCode == 0) runtime.Failures = 0;
                    else runtime.Failures++;
                    if (service.Restart == "never" || (service.Restart == "on-failure" && exitCode == 0))
                        return;
                }

                if (!runtime.DesiredRunning) return;
                await DelayBeforeRestartAsync(runtime.Failures, token, service.Name);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                runtime.Failures++;
                runtime.Healthy = service.HealthPath is null ? null : false;
                runtime.LastEvent = "Supervisor error";
                AddLog(service.Name, $"supervisor error: {ex.Message}");
                if (service.Restart == "never" || !runtime.DesiredRunning) return;
                await DelayBeforeRestartAsync(runtime.Failures, token, service.Name);
            }
            finally
            {
                runtime.Process = null;
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited)
                            await StopProcessAsync(process, service.StopGracePeriod);
                    }
                    catch (InvalidOperationException) { }
                    process.Dispose();
                }
            }
        }
        runtime.LastEvent = "Stopped";
        runtime.Healthy = service.HealthPath is null ? null : false;
        AddLog(service.Name, "stopped.");
    }

    private Process StartProcess(ServiceConfig service, ServiceRuntime runtime)
    {
        var psi = new ProcessStartInfo("/usr/bin/setsid")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = service.WorkingDirectory
                ?? Path.GetDirectoryName(_configPath)
                ?? Environment.CurrentDirectory
        };
        psi.ArgumentList.Add("--wait");
        psi.ArgumentList.Add("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(service.Command);
        if (service.Port.HasValue) psi.Environment["PORT"] = service.Port.Value.ToString();
        foreach (var pair in service.Environment) psi.Environment[pair.Key] = pair.Value;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) AddLog(service.Name, e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) AddLog(service.Name, e.Data, "stderr"); };
        if (!process.Start()) throw new InvalidOperationException("Process.Start returned false.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<bool> WaitUntilReadyAsync(ServiceConfig service, Process process, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + service.ReadyTimeout;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var url = BuildHealthUrl(service);
        while (DateTimeOffset.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (process.HasExited) return false;
            if (await IsHealthyAsync(client, url, token)) return true;
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
        }
        return false;
    }

    private static async Task<MonitorResult> MonitorHealthAndExitAsync(
        ServiceConfig service,
        Process process,
        Task exitTask,
        ServiceRuntime runtime,
        CancellationToken token)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var completed = await Task.WhenAny(exitTask, Task.Delay(service.HealthInterval, token));
            if (completed == exitTask) return MonitorResult.Exited;
            if (token.IsCancellationRequested) return MonitorResult.Cancelled;
            if (process.HasExited) return MonitorResult.Exited;
            if (await IsHealthyAsync(client, BuildHealthUrl(service), token))
            {
                failures = 0;
                runtime.Healthy = true;
            }
            else
            {
                failures++;
                runtime.Healthy = false;
            }
            if (failures >= service.HealthFailures) return MonitorResult.Unhealthy;
        }
        return MonitorResult.Cancelled;
    }

    private static async Task<bool> IsHealthyAsync(HttpClient client, string url, CancellationToken token)
    {
        try
        {
            using var response = await client.GetAsync(url, token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private static string BuildHealthUrl(ServiceConfig service) =>
        $"http://127.0.0.1:{service.Port!.Value}{service.HealthPath}";

    private static async Task<MonitorResult> WaitForExitAsync(Task exitTask, CancellationToken token)
    {
        try { await exitTask; return MonitorResult.Exited; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return MonitorResult.Cancelled; }
    }

    private static async Task StopProcessAsync(Process process, TimeSpan grace)
    {
        if (process.HasExited) return;
        try
        {
            await SendProcessGroupSignalAsync(process.Id, "-TERM");
            var exitTask = process.WaitForExitAsync();
            var completed = await Task.WhenAny(exitTask, Task.Delay(grace));
            if (completed == exitTask)
                return;
            if (!process.HasExited)
            {
                await SendProcessGroupSignalAsync(process.Id, "-KILL");
                await process.WaitForExitAsync();
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.WriteLine($"Unable to terminate process tree: {ex.Message}");
        }
    }

    private static async Task SendProcessGroupSignalAsync(int processId, string signal)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/kill")
        {
            ArgumentList = { signal, "--", $"-{processId}" },
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (process is not null) await process.WaitForExitAsync();
    }

    private async Task DelayBeforeRestartAsync(int failures, CancellationToken token, string service)
    {
        var seconds = Math.Min(30, Math.Pow(2, Math.Clamp(failures - 1, 0, 5)));
        AddLog(service, $"Restarting in {seconds:0}s.");
        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
    }

    private static string ReadExistingLockDetails(string lockInfoPath)
    {
        try
        {
            var details = File.ReadAllText(lockInfoPath).Trim();
            return string.IsNullOrEmpty(details) ? "" : $" ({details})";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private static void WriteLockDetails(string lockInfoPath, int? dashboardPort)
    {
        var metadata = $"PID={Environment.ProcessId}; dashboard port={dashboardPort?.ToString() ?? "unknown"}";
        File.WriteAllText(lockInfoPath, metadata);
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        RequestShutdown("SIGINT");
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        _shutdown.Cancel();
        foreach (var runtime in _runtimes.Values)
            runtime.Cancellation.Cancel();
    }

    public void RequestShutdown(string signal)
    {
        _shutdown.Cancel();
        AddLog(null, $"Shutdown requested ({signal}).");
    }

    private void AddLog(string? service, string message, string stream = "stdout")
    {
        var entry = new LogEntry(
            DateTimeOffset.Now,
            service,
            stream,
            message);
        _logs.Enqueue(entry);
        while (_logs.Count > 5000 && _logs.TryDequeue(out _)) { }
        Console.WriteLine($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss}] {(service is null ? "opensauce" : $"[{service}]")} {message}");
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        foreach (var runtime in _runtimes.Values)
        {
            runtime.DesiredRunning = false;
            runtime.Cancellation.Cancel();
            if (runtime.Process is { } process)
                await StopProcessAsync(process, runtime.Service.StopGracePeriod);
        }
        foreach (var worker in _workers.ToArray())
        {
            try { await worker; } catch { }
        }
        _lock?.Dispose();
        _shutdown.Dispose();
        foreach (var runtime in _runtimes.Values)
            runtime.Cancellation.Dispose();
    }

    private sealed class ServiceRuntime
    {
        public ServiceRuntime(ServiceConfig service)
        {
            Service = service;
        }

        public ServiceConfig Service;
        public CancellationTokenSource Cancellation = new();
        public Process? Process;
        public bool DesiredRunning = true;
        public bool? Healthy;
        public int Attempt;
        public int Failures;
        public string LastEvent = "Starting";
        public Task? Worker;
    }

    private enum MonitorResult { Exited, Unhealthy, Cancelled }
}

public sealed record ServiceStatus(
    string Name,
    string DesiredState,
    bool Running,
    int? Pid,
    int Attempt,
    int Failures,
    bool? Healthy,
    string LastEvent);

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    string? Service,
    string Stream,
    string Message);
