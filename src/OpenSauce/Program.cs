using OpenSauce.Configuration;
using OpenSauce.Localization;
using OpenSauce.Runtime;
using OpenSauce.Web;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace OpenSauce;

internal static class Program
{
    private static readonly JsonSerializerOptions DashboardJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static async Task<int> Main(string[] args)
    {
        var locale = Locale.Load();
        if (args.Length == 0)
        {
            PrintHelp(locale);
            return 0;
        }

        try
        {
            if (args[0] is "--help" or "-h" or "help")
            {
                PrintHelp(locale);
                return 0;
            }
            if (args[0].Equals("man", StringComparison.OrdinalIgnoreCase))
            {
                PrintManual(locale);
                return 0;
            }
            if (args[0].Equals("locale", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length != 2)
                    throw new ArgumentException(locale == "ja"
                        ? "使い方: sauce locale ja または sauce locale us"
                        : "Usage: sauce locale ja or sauce locale us");
                var code = args[1].ToLowerInvariant();
                Locale.Save(code);
                var newLocale = Locale.Load();
                Console.WriteLine(newLocale == "ja"
                    ? $"ロケールを {code} に設定しました。"
                    : $"Locale set to {code}.");
                return 0;
            }
            if (args[0] == "--supervisor")
            {
                EnsureLinux();
                var supervisorConfigPath = GetFileOption(args)
                    ?? throw new ArgumentException("Supervisor requires -f <config>.");
                var config = await ToshilConfig.LoadAsync(supervisorConfigPath);
                await RunSupervisorAsync(
                    config,
                    Path.GetFullPath(supervisorConfigPath),
                    args,
                    GetOptionValue(args, "--ready-file"));
                return 0;
            }
            var fileOptionPath = GetFileOption(args);
            var command = args[0].ToLowerInvariant();
            var configPath = fileOptionPath
                ?? (args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
                ? args[1]
                : ".toshil.toml");
            switch (command)
            {
                case "-f":
                case "apply":
                {
                    EnsureLinux();
                    if (fileOptionPath is null)
                        throw new ArgumentException("apply requires -f <config>.");
                    var config = await ToshilConfig.LoadAsync(fileOptionPath);
                    if (args.Contains("--foreground", StringComparer.OrdinalIgnoreCase))
                    {
                        await RunSupervisorAsync(config, Path.GetFullPath(fileOptionPath), args);
                    }
                    else
                    {
                        var appliedToDaemon = await TryApplyToInstalledDaemonAsync(
                            fileOptionPath,
                            GetDashboardPort(args));
                        if (!appliedToDaemon)
                            await StartBackgroundSupervisorAsync(fileOptionPath, GetDashboardPort(args));
                    }
                    return 0;
                }
                case "install":
                {
                    EnsureLinux();
                    await InstallUserServiceAsync(locale);
                    return 0;
                }
                case "daemon":
                {
                    EnsureLinux();
                    await RunDaemonAsync(args);
                    return 0;
                }
                case "daemon-start":
                {
                    EnsureLinux();
                    await StartBackgroundDaemonAsync(
                        GetOptionValue(args, "--config-dir") ?? GetOpenSauceConfigDirectory(),
                        GetDashboardPort(args));
                    return 0;
                }
                case "daemon-stop":
                {
                    EnsureLinux();
                    await StopDaemonAsync(GetDashboardPort(args), locale);
                    return 0;
                }
                case "stop":
                {
                    EnsureLinux();
                    if (args.Length < 2 || !args[1].Equals("service", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException(locale == "ja"
                            ? "使い方: sauce stop service [名前]"
                            : "Usage: sauce stop service [name]");
                    var service = GetPositionalArgument(args, 2);
                    await StopManagedServicesAsync(service, GetDashboardPort(args), locale);
                    return 0;
                }
                case "delete":
                {
                    EnsureLinux();
                    if (args.Length < 2 || !args[1].Equals("service", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException(locale == "ja"
                            ? "使い方: sauce delete service [名前]"
                            : "Usage: sauce delete service [name]");
                    var service = GetPositionalArgument(args, 2);
                    await DeleteManagedServicesAsync(service, GetDashboardPort(args), locale);
                    return 0;
                }
                case "get":
                {
                    if (args.Length < 2 || !args[1].Equals("service", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException(locale == "ja"
                            ? "使い方: sauce get service [名前]"
                            : "Usage: sauce get service [name]");
                    }
                    var name = GetPositionalArgument(args, 2);
                    await PrintServicesAsync(name, GetDashboardPort(args), locale);
                    return 0;
                }
                case "logs":
                {
                    var service = GetPositionalArgument(args, 1);
                    await PrintLogsAsync(service, GetDashboardPort(args));
                    return 0;
                }
                case "validate":
                {
                    var config = await ToshilConfig.LoadAsync(configPath);
                    Console.WriteLine(locale == "ja"
                        ? $"設定は有効です: {config.Services.Count} サービス。"
                        : $"Configuration is valid: {config.Services.Count} service(s).");
                    foreach (var service in config.Services)
                        Console.WriteLine($"  {service.Name}: {service.Command}");
                    return 0;
                }
                case "run":
                case "start":
                {
                    EnsureLinux();
                    var config = await ToshilConfig.LoadAsync(configPath);
                    await using var supervisor = new Supervisor(config, Path.GetFullPath(configPath));
                    await using var dashboard = new DashboardServer(GetDashboardPort(args), configPath, supervisor, Locale.Load());
                    await dashboard.StartAsync();
                    await supervisor.RunAsync(dashboardPort: GetDashboardPort(args));
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"Unknown command: {command}");
                    PrintHelp(Locale.Load());
                    return 2;
            }
        }
        catch (ToshilSyntaxException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (ToshilValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"OpenSauce: {ex.Message}");
            return 1;
        }
    }

    private static void EnsureLinux()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("OpenSauce process supervision currently requires Linux.");
    }

    private static async Task RunSupervisorAsync(
        ToshilConfig config,
        string configPath,
        string[] args,
        string? readyFile = null)
    {
        await using var supervisor = new Supervisor(config, Path.GetFullPath(configPath));
        await using var dashboard = new DashboardServer(GetDashboardPort(args), configPath, supervisor, Locale.Load());
        var dashboardPort = GetDashboardPort(args);
        await supervisor.RunAsync(async () =>
        {
            await dashboard.StartAsync();
            if (readyFile is not null)
                await File.WriteAllTextAsync(readyFile, "");
        }, dashboardPort: dashboardPort);
    }

    private static async Task RunDaemonAsync(string[] args)
    {
        var configDirectory = GetOptionValue(args, "--config-dir")
            ?? GetOpenSauceConfigDirectory();
        var configStore = new ActiveConfigStore(configDirectory);
        ActiveConfig? activeConfig;
        try
        {
            activeConfig = await configStore.LoadAsync();
        }
        catch (Exception ex) when (
            ex is JsonException
                or InvalidDataException
                or FileNotFoundException
                or ToshilSyntaxException
                or ToshilValidationException
                or ToshilCsxException)
        {
            Console.WriteLine(
                "Warning: active configuration could not be loaded; " +
                "starting the daemon without managed services.");
            Console.WriteLine($"Warning details: {ex.Message}");
            activeConfig = null;
        }
        var configPath = activeConfig?.SourcePath ?? configStore.DefaultConfigPath;
        var dashboardPath = activeConfig?.StoredPath ?? configStore.DefaultConfigPath;

        await using var supervisor = new Supervisor(
            activeConfig?.Config ?? ToshilConfig.Empty,
            configPath);
        await using var dashboard = new DashboardServer(
            GetDashboardPort(args),
            dashboardPath,
            supervisor,
            Locale.Load(),
            configStore);
        await supervisor.RunAsync(
            async () =>
            {
                await dashboard.StartAsync();
                var readyFile = GetOptionValue(args, "--ready-file");
                if (readyFile is not null)
                    await File.WriteAllTextAsync(readyFile, "");
            },
            keepAliveWhenIdle: true,
            dashboardPort: GetDashboardPort(args));
    }

    private static async Task<bool> TryApplyToInstalledDaemonAsync(string configPath, int dashboardPort)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var baseUrl = $"http://127.0.0.1:{dashboardPort}";
        HttpResponseMessage daemonResponse;
        try
        {
            daemonResponse = await client.GetAsync($"{baseUrl}/api/daemon");
        }
        catch (HttpRequestException)
        {
            return false;
        }

        using (daemonResponse)
        {
            if (!daemonResponse.IsSuccessStatusCode)
                return false;
            var daemon = await daemonResponse.Content.ReadFromJsonAsync<DaemonInfo>(DashboardJsonOptions);
            if (daemon?.Managed != true)
                return false;
        }

        var sourcePath = Path.GetFullPath(configPath);
        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        var source = await File.ReadAllTextAsync(sourcePath);
        var url = $"{baseUrl}/api/config?format={Uri.EscapeDataString(extension)}" +
            $"&source={Uri.EscapeDataString(sourcePath)}";
        using var content = new StringContent(source, Encoding.UTF8, "text/plain");
        using var response = await client.PutAsync(url, content);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            var message = "Dashboard rejected the configuration.";
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("error", out var error))
                    message = error.GetString() ?? message;
            }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }

        Console.WriteLine("Configuration applied to the resident toshil-sauce service.");
        return true;
    }

    private static async Task StartBackgroundSupervisorAsync(string configPath, int dashboardPort)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine the current executable path.");
        var invocation = new List<string>();
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(assemblyPath))
                throw new InvalidOperationException("Unable to determine the application assembly path.");
            invocation.Add(executable);
            invocation.Add(assemblyPath);
        }
        else
        {
            invocation.Add(executable);
        }
        invocation.Add("--supervisor");
        invocation.Add("-f");
        invocation.Add(Path.GetFullPath(configPath));
        invocation.Add("--dashboard");
        invocation.Add(dashboardPort.ToString(System.Globalization.CultureInfo.InvariantCulture));

        await StartBackgroundProcessAsync(
            invocation,
            dashboardPort,
            "Supervisor started in the background. Check status with 'sauce get service' and logs with 'sauce logs'.");
    }

    private static async Task StartBackgroundDaemonAsync(string configDirectory, int dashboardPort)
    {
        if (await IsManagedDaemonRunningAsync(dashboardPort))
        {
            Console.WriteLine("Daemon is already running.");
            return;
        }

        var invocation = GetCurrentCommand();
        invocation.Add("daemon");
        invocation.Add("--config-dir");
        invocation.Add(configDirectory);
        invocation.Add("--dashboard");
        invocation.Add(dashboardPort.ToString(System.Globalization.CultureInfo.InvariantCulture));

        await StartBackgroundProcessAsync(
            invocation,
            dashboardPort,
            "Daemon started in the background.");
    }

    private static async Task StartBackgroundProcessAsync(
        List<string> invocation,
        int dashboardPort,
        string successMessage)
    {
        var readyDirectory = Path.Combine(Path.GetTempPath(), $"opensauce-{Guid.NewGuid():N}");
        Directory.CreateDirectory(readyDirectory);
        var readyFile = Path.Combine(readyDirectory, "ready");
        var startupLog = Path.Combine(readyDirectory, "startup.log");
        invocation.Add("--ready-file");
        invocation.Add(readyFile);

        try
        {
            var startInfo = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false
            };
            startInfo.Environment["OPENSAUCE_STARTUP_LOG"] = startupLog;
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(
                "exec /usr/bin/setsid --fork \"$@\" >\"$OPENSAUCE_STARTUP_LOG\" 2>&1 </dev/null");
            startInfo.ArgumentList.Add("sauce");
            foreach (var argument in invocation)
                startInfo.ArgumentList.Add(argument);

            using var launcher = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Unable to start the background supervisor.");
            await launcher.WaitForExitAsync();
            if (launcher.ExitCode != 0)
                throw new InvalidOperationException($"Unable to start the background supervisor (exit code {launcher.ExitCode}).");

            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (File.Exists(readyFile))
                {
                    if (File.Exists(startupLog))
                    {
                        foreach (var line in File.ReadLines(startupLog))
                        {
                            if (line.StartsWith("Warning", StringComparison.Ordinal))
                                Console.WriteLine(line);
                        }
                    }
                    Console.WriteLine(successMessage);
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }

            var startupError = File.Exists(startupLog)
                ? File.ReadAllText(startupLog).Trim()
                : "";
            throw new InvalidOperationException(
                $"Background supervisor did not start on port {dashboardPort}. " +
                (string.IsNullOrWhiteSpace(startupError)
                    ? "Check whether another supervisor is running."
                    : startupError));
        }
        finally
        {
            if (File.Exists(readyFile))
                File.Delete(readyFile);
            if (File.Exists(startupLog))
                File.Delete(startupLog);
            if (Directory.Exists(readyDirectory))
                Directory.Delete(readyDirectory);
        }
    }

    private static async Task<bool> IsManagedDaemonRunningAsync(int dashboardPort)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var response = await client.GetAsync(
                $"http://127.0.0.1:{dashboardPort}/api/daemon");
            if (!response.IsSuccessStatusCode)
                return false;
            var daemon = await response.Content.ReadFromJsonAsync<DaemonInfo>(DashboardJsonOptions);
            return daemon?.Managed == true;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task StopDaemonAsync(int dashboardPort, string locale)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var baseUrl = $"http://127.0.0.1:{dashboardPort}";
        HttpResponseMessage daemonResponse;
        try
        {
            daemonResponse = await client.GetAsync($"{baseUrl}/api/daemon");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "Unable to contact the daemon. It may not be running.",
                ex);
        }

        using (daemonResponse)
        {
            if (!daemonResponse.IsSuccessStatusCode)
                throw new InvalidOperationException("Unable to contact the daemon.");
            var daemon = await daemonResponse.Content.ReadFromJsonAsync<DaemonInfo>(DashboardJsonOptions);
            if (daemon?.Managed != true)
                throw new InvalidOperationException(
                    "The dashboard is not a managed daemon.");
        }

        using var response = await client.PostAsync($"{baseUrl}/api/daemon/stop", null);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Daemon rejected the stop request: {(int)response.StatusCode}.");

        var stopped = false;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                using var check = await client.GetAsync($"{baseUrl}/api/daemon");
                if (!check.IsSuccessStatusCode)
                {
                    stopped = true;
                    break;
                }
            }
            catch (HttpRequestException)
            {
                stopped = true;
                break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        if (!stopped)
            throw new InvalidOperationException(
                "Daemon stop was requested, but the daemon did not exit.");

        Console.WriteLine(locale == "ja"
            ? "デーモンを停止しました。"
            : "Daemon stopped.");
    }

    private static async Task InstallUserServiceAsync(string locale)
    {
        var configDirectory = GetOpenSauceConfigDirectory();
        var unitDirectory = Path.Combine(GetUserConfigHome(), "systemd", "user");
        Directory.CreateDirectory(unitDirectory);
        Directory.CreateDirectory(configDirectory);

        var invocation = GetCurrentCommand();
        invocation.Add("daemon");
        invocation.Add("--config-dir");
        invocation.Add(configDirectory);
        var execStart = string.Join(' ', invocation.Select(QuoteSystemdArgument));
        var unit = $"""
            [Unit]
            Description=Toshil Sauce daemon
            After=network.target

            [Service]
            Type=simple
            ExecStart={execStart}
            WorkingDirectory=%h
            Restart=on-failure
            RestartSec=2s

            [Install]
            WantedBy=default.target
            """;
        var unitPath = Path.Combine(unitDirectory, "toshil-sauce.service");
        if (File.Exists(unitPath))
        {
            Console.Write(locale == "ja"
                ? $"{unitPath} は既に存在します。上書きしますか？ [y/N]: "
                : $"{unitPath} already exists. Overwrite? [y/N]: ");
            var answer = Console.ReadLine()?.Trim();
            var overwrite = answer is not null
                && (answer.Equals("y", StringComparison.OrdinalIgnoreCase)
                    || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || answer.Equals("はい", StringComparison.OrdinalIgnoreCase));
            if (!overwrite)
            {
                Console.WriteLine(locale == "ja"
                    ? "インストールをキャンセルしました。"
                    : "Installation cancelled.");
                return;
            }
        }
        await File.WriteAllTextAsync(unitPath, unit + Environment.NewLine);
        await RunSystemctlUserAsync("daemon-reload");
        await RunSystemctlUserAsync("enable", "--now", "toshil-sauce.service");
        Console.WriteLine($"Installed and started user service toshil-sauce: {unitPath}");
        Console.WriteLine("toshil-network was not installed because its daemon is not implemented yet.");
    }

    private static async Task StopManagedServicesAsync(
        string? service,
        int dashboardPort,
        string locale)
    {
        var names = service is null
            ? await GetManagedServiceNamesAsync(dashboardPort)
            : [service];
        foreach (var name in names)
            await PostServiceActionAsync(name, "stop", dashboardPort);

        Console.WriteLine(locale == "ja"
            ? service is null
                ? "すべてのサービスを停止しました。"
                : $"サービスを停止しました: {service}"
            : service is null
                ? "Stopped all services."
                : $"Stopped service: {service}");
    }

    private static async Task DeleteManagedServicesAsync(
        string? service,
        int dashboardPort,
        string locale)
    {
        var names = service is null
            ? await GetManagedServiceNamesAsync(dashboardPort)
            : [service];
        foreach (var name in names)
            await DeleteManagedServiceAsync(name, dashboardPort);

        Console.WriteLine(locale == "ja"
            ? service is null
                ? "すべてのサービスを削除しました。"
                : $"サービスを削除しました: {service}"
            : service is null
                ? "Deleted all services."
                : $"Deleted service: {service}");
    }

    private static async Task<string[]> GetManagedServiceNamesAsync(int dashboardPort)
    {
        var statuses = await GetDashboardDataAsync<ServiceStatus[]>(
            $"http://127.0.0.1:{dashboardPort}/api/status");
        return statuses
            .Select(status => status.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task PostServiceActionAsync(
        string service,
        string action,
        int dashboardPort)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var url = $"http://127.0.0.1:{dashboardPort}/api/services/" +
            Uri.EscapeDataString(service) + "/" + action;
        using var response = await client.PostAsync(url, null);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                GetDashboardError(body, $"Unable to {action} service: {service}"));
    }

    private static async Task DeleteManagedServiceAsync(
        string service,
        int dashboardPort)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var url = $"http://127.0.0.1:{dashboardPort}/api/services/" +
            Uri.EscapeDataString(service);
        using var response = await client.DeleteAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                GetDashboardError(body, $"Unable to delete service: {service}"));
    }

    private static string GetDashboardError(string body, string fallback)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error))
                return error.GetString() ?? fallback;
        }
        catch (JsonException) { }
        return fallback;
    }

    private static string GetOpenSauceConfigDirectory()
        => Path.Combine(GetUserConfigHome(), "opensauce");

    private static string GetUserConfigHome()
    {
        var configHome = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(configHome))
            throw new InvalidOperationException("Unable to determine the user's config directory.");
        return configHome;
    }

    private static List<string> GetCurrentCommand()
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine the current executable path.");
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(assemblyPath))
                throw new InvalidOperationException("Unable to determine the application assembly path.");
            return [executable, assemblyPath];
        }
        return [executable];
    }

    private static string QuoteSystemdArgument(string value) =>
        "\"" + value.Replace("%", "%%").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static async Task RunSystemctlUserAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("systemctl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("--user");
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start systemctl.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"systemctl --user {string.Join(' ', arguments)} failed: {stderr.Trim()}");
        if (!string.IsNullOrWhiteSpace(stdout))
            Console.Write(stdout);
    }

    private static string? GetFileOption(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("-f", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string? GetOptionValue(string[] args, string option)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(option, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static string? GetPositionalArgument(string[] args, int startIndex)
    {
        for (var i = startIndex; i < args.Length; i++)
        {
            if (args[i] is "-f" or "--dashboard")
            {
                i++;
                continue;
            }
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                return args[i];
        }
        return null;
    }

    private static async Task PrintServicesAsync(string? name, int dashboardPort, string locale)
    {
        var services = await GetDashboardDataAsync<ServiceStatus[]>(
            $"http://127.0.0.1:{dashboardPort}/api/status");
        var selected = services
            .Where(service => name is null || service.Name.Equals(name, StringComparison.Ordinal))
            .OrderBy(service => service.Name, StringComparer.Ordinal)
            .ToArray();
        if (name is not null && selected.Length == 0)
            throw new KeyNotFoundException($"Unknown service: {name}");

        Console.WriteLine(locale == "ja"
            ? "名前\t状態\tPID\tヘルス\t試行回数\tイベント"
            : "NAME\tSTATE\tPID\tHEALTH\tATTEMPT\tEVENT");
        foreach (var service in selected)
        {
            var state = service.Running
                ? "running"
                : service.DesiredState == "running" ? "starting" : "stopped";
            var health = service.Healthy is null
                ? locale == "ja" ? "監視なし" : "not monitored"
                : service.Running
                    ? service.Healthy.Value ? "healthy" : "unhealthy"
                    : "-";
            Console.WriteLine(
                $"{service.Name}\t{state}\t{service.Pid?.ToString() ?? "-"}\t{health}\t" +
                $"{service.Attempt}\t{service.LastEvent}");
        }
    }

    private static async Task PrintLogsAsync(string? service, int dashboardPort)
    {
        var query = service is null ? "" : $"&service={Uri.EscapeDataString(service)}";
        var logs = await GetDashboardDataAsync<LogEntry[]>(
            $"http://127.0.0.1:{dashboardPort}/api/logs?limit=1000{query}");
        foreach (var entry in logs)
            Console.WriteLine(
                $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss}] " +
                $"{(entry.Service is null ? "opensauce" : $"[{entry.Service}]")} " +
                $"[{entry.Stream}] {entry.Message}");
    }

    private static async Task<T> GetDashboardDataAsync<T>(string url)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync(url);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Dashboard returned HTTP {(int)response.StatusCode}.");
            var json = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<T>(json, DashboardJsonOptions)
                ?? throw new InvalidOperationException("Dashboard returned an empty response.");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "Unable to contact the supervisor dashboard. Start it with 'sauce daemon-start' or " +
                "'sauce apply -f <config>'. " +
                $"Details: {GetExceptionSummary(ex)}", ex);
        }
        catch (TaskCanceledException ex)
        {
            throw new InvalidOperationException(
                $"Timed out while contacting the supervisor dashboard. Details: {GetExceptionSummary(ex)}", ex);
        }
    }

    private static string GetExceptionSummary(Exception exception) =>
        exception.InnerException?.Message ?? exception.Message;

    private static int GetDashboardPort(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals("--dashboard", StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(args[i + 1], out var port) || port is < 1 or > 65535)
                throw new ArgumentException("--dashboard must be a port between 1 and 65535.");
            return port;
        }
        return 5891;
    }

    private static void PrintHelp(string locale)
    {
        if (locale == "ja")
        {
            Console.WriteLine("OpenSauce - TOSHIL プロセスオーケストレーター");
            Console.WriteLine();
            Console.WriteLine("使い方:");
            Console.WriteLine("  sauce -f <設定>          TOML、JSONC、CSXマニフェストを適用");
            Console.WriteLine("  sauce apply -f <設定>    バックグラウンドで適用");
            Console.WriteLine("    --foreground           フォアグラウンドで起動");
            Console.WriteLine("  sauce get service [名前] サービス状態を表示");
            Console.WriteLine("  sauce logs [サービス名]  ログを表示");
            Console.WriteLine("  sauce install            ユーザー systemd にデーモンを登録");
            Console.WriteLine("  sauce daemon-start       systemdなしでデーモンを起動");
            Console.WriteLine("  sauce daemon-stop        systemdなしでデーモンを停止");
            Console.WriteLine("  sauce stop service [名前] サービスを停止");
            Console.WriteLine("  sauce delete service [名前] サービスを削除");
            Console.WriteLine("  sauce validate [設定]    マニフェストを検証");
            Console.WriteLine("  sauce run [設定]         スーパーバイザーを起動");
            Console.WriteLine("  sauce locale ja|us       CLIとダッシュボードの言語を変更");
            Console.WriteLine("  sauce man                マニュアルを表示");
            Console.WriteLine("  sauce --help             ヘルプを表示");
            Console.WriteLine();
            Console.WriteLine("既定の設定: .toshil.toml");
            return;
        }

        Console.WriteLine("OpenSauce - TOSHIL process orchestrator");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  sauce -f <config>         Apply a config in the background");
        Console.WriteLine("  sauce apply -f <config>   Apply a config in the background");
        Console.WriteLine("    --foreground            Run the supervisor in the foreground");
        Console.WriteLine("  sauce get service [name]  Show service status");
        Console.WriteLine("  sauce logs [service]      Show logs");
        Console.WriteLine("  sauce install             Install and start the user systemd daemon");
        Console.WriteLine("  sauce daemon-start        Start the daemon without systemd");
        Console.WriteLine("  sauce daemon-stop         Stop the daemon without systemd");
        Console.WriteLine("  sauce stop service [name] Stop a managed service");
        Console.WriteLine("  sauce delete service [name] Delete a managed service");
        Console.WriteLine("  sauce validate [config]   Validate a TOML, JSONC, or CSX configuration");
        Console.WriteLine("  sauce run [config]        Run the supervisor in the foreground");
        Console.WriteLine("  sauce locale ja|us        Change CLI and dashboard language");
        Console.WriteLine("  sauce man                 Show the manual");
        Console.WriteLine("  sauce --help              Show this help");
        Console.WriteLine();
        Console.WriteLine("Default config: .toshil.toml");
    }

    private static void PrintManual(string locale)
    {
        if (locale == "ja")
        {
            Console.WriteLine("""
SAUCE マニュアル

使用例:
  sauce apply -f ./service.toshil.jsonc
  sauce apply -f ./service.toshil.jsonc --foreground
  sauce get service
  sauce get service web
  sauce logs web
  sauce install
  sauce daemon-start
  sauce daemon-stop
  sauce stop service web
  sauce delete service web
  sauce validate ./service.toshil.jsonc
  sauce locale ja
  sauce locale us

マニフェスト:
  TOMLでは [service-name] と cmd を定義します。
  JSONCではサービス名をキーに cmd を定義します。
  CSXではDictionary<string, object?>を返します。
  コメント、末尾カンマ、.json/.jsonc、.csx をサポートします。

ダッシュボード:
  --dashboard <port> を指定するとローカルWebダッシュボードを起動します。
  既定ポートは 5891 です。

ロケール:
  設定は ~/.config/opensauce/locale に保存されます。
""");
            return;
        }
        Console.WriteLine("""
SAUCE MANUAL

Examples:
  sauce apply -f ./service.toshil.jsonc
  sauce apply -f ./service.toshil.jsonc --foreground
  sauce get service
  sauce get service web
  sauce logs web
  sauce install
  sauce daemon-start
  sauce daemon-stop
  sauce stop service web
  sauce delete service web
  sauce validate ./service.toshil.jsonc
  sauce locale ja
  sauce locale us

Manifests:
  TOML uses [service-name] tables with cmd.
  JSONC uses service names as top-level keys with cmd.
  CSX returns a Dictionary<string, object?>.
  Comments, trailing commas, .json/.jsonc, and .csx are supported.

Dashboard:
  Use --dashboard <port> to start the local Web dashboard.
  The default port is 5891.

Locale:
  Saved in ~/.config/opensauce/locale.
""");
    }

    private sealed record DaemonInfo(bool Managed);
}
