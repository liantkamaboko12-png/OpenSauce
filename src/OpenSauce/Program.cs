using OpenSauce.Configuration;
using OpenSauce.Localization;
using OpenSauce.Runtime;
using OpenSauce.Web;

namespace OpenSauce;

internal static class Program
{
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
                    await RunSupervisorAsync(config, fileOptionPath, args);
                    return 0;
                }
                case "get":
                {
                    if (args.Length < 2 || !args[1].Equals("service", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArgumentException(locale == "ja"
                            ? "使い方: sauce get service [名前] [-f <設定>] "
                            : "Usage: sauce get service [name] [-f <config>] ");
                    }
                    var name = args.Skip(2)
                        .FirstOrDefault(arg => !arg.Equals("-f", StringComparison.OrdinalIgnoreCase)
                            && arg != fileOptionPath);
                    await PrintServicesAsync(configPath, name, locale);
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
                    await supervisor.RunAsync();
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"Unknown command: {command}");
                    PrintHelp(Locale.Load());
                    return 2;
            }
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

    private static async Task RunSupervisorAsync(ToshilConfig config, string configPath, string[] args)
    {
        await using var supervisor = new Supervisor(config, Path.GetFullPath(configPath));
        await using var dashboard = new DashboardServer(GetDashboardPort(args), configPath, supervisor, Locale.Load());
        await dashboard.StartAsync();
        await supervisor.RunAsync();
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

    private static async Task PrintServicesAsync(string configPath, string? name, string locale)
    {
        var config = await ToshilConfig.LoadAsync(configPath);
        var services = config.Services
            .Where(service => name is null || service.Name.Equals(name, StringComparison.Ordinal))
            .OrderBy(service => service.Name, StringComparer.Ordinal)
            .ToArray();
        if (name is not null && services.Length == 0)
            throw new KeyNotFoundException($"Unknown service: {name}");

        Console.WriteLine(locale == "ja"
            ? "名前\tポート\t再起動\tヘルス\tコマンド"
            : "NAME\tPORT\tRESTART\tHEALTH\tCOMMAND");
        foreach (var service in services)
        {
            Console.WriteLine(
                $"{service.Name}\t" +
                $"{service.Port?.ToString() ?? "-"}\t" +
                $"{service.Restart}\t" +
                $"{service.HealthPath ?? "-"}\t" +
                $"{service.Command}");
        }
    }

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
            Console.WriteLine("  sauce -f <設定>          TOMLまたはJSONCマニフェストを適用");
            Console.WriteLine("  sauce apply -f <設定>    TOMLまたはJSONCマニフェストを適用");
            Console.WriteLine("  sauce get service [名前] 設定済みサービスを一覧");
            Console.WriteLine("  sauce get service [名前] -f <設定>");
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
        Console.WriteLine("  sauce -f <config>         Apply a TOML or JSONC configuration");
        Console.WriteLine("  sauce apply -f <config>   Apply a TOML or JSONC configuration");
        Console.WriteLine("  sauce get service [name]  List configured services");
        Console.WriteLine("  sauce get service [name] -f <config>");
        Console.WriteLine("  sauce validate [config]   Validate a TOML or JSONC configuration");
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
  sauce -f ./service.toshil.jsonc
  sauce get service
  sauce get service web -f ./service.toshil.jsonc
  sauce validate ./service.toshil.jsonc
  sauce locale ja
  sauce locale us

マニフェスト:
  TOMLでは [service-name] と cmd を定義します。
  JSONCではサービス名をキーに cmd を定義します。
  コメント、末尾カンマ、.json/.jsonc をサポートします。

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
  sauce -f ./service.toshil.jsonc
  sauce get service
  sauce get service web -f ./service.toshil.jsonc
  sauce validate ./service.toshil.jsonc
  sauce locale ja
  sauce locale us

Manifests:
  TOML uses [service-name] tables with cmd.
  JSONC uses service names as top-level keys with cmd.
  Comments, trailing commas, and .json/.jsonc are supported.

Dashboard:
  Use --dashboard <port> to start the local Web dashboard.
  The default port is 5891.

Locale:
  Saved in ~/.config/opensauce/locale.
""");
    }
}
