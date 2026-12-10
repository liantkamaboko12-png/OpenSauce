using OpenSauce.Configuration;
using OpenSauce.Runtime;
using OpenSauce.Web;

namespace OpenSauce;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            PrintHelp();
            return 0;
        }

        try
        {
            var command = args[0].ToLowerInvariant();
            var configPath = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
                ? args[1]
                : ".toshil.toml";
            switch (command)
            {
                case "validate":
                {
                    var config = await ToshilConfig.LoadAsync(configPath);
                    Console.WriteLine($"Configuration is valid: {config.Services.Count} service(s).");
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
                    await using var dashboard = new DashboardServer(GetDashboardPort(args), configPath, supervisor);
                    await dashboard.StartAsync();
                    await supervisor.RunAsync();
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"Unknown command: {command}");
                    PrintHelp();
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

    private static void PrintHelp()
    {
        Console.WriteLine("OpenSauce - TOSHIL process orchestrator (MVP)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  sauce validate [config]   Validate a TOML or JSONC configuration");
        Console.WriteLine("  sauce run [config]        Run the supervisor in the foreground");
        Console.WriteLine("  sauce run [config] --dashboard <port>");
        Console.WriteLine("                            Run the local Web dashboard");
        Console.WriteLine("  sauce start [config]      Alias for run (foreground)");
        Console.WriteLine("  sauce help                Show this help");
        Console.WriteLine();
        Console.WriteLine("Default config: .toshil.toml");
    }
}
