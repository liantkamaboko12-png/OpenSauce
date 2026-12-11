namespace OpenSauce.Configuration;

public sealed record ServiceConfig(
    string Name,
    string Command,
    int? Port,
    string Restart,
    string? HealthPath,
    TimeSpan ReadyTimeout,
    TimeSpan HealthInterval,
    int HealthFailures,
    TimeSpan StopGracePeriod,
    IReadOnlyDictionary<string, string> Environment,
    string? WorkingDirectory);
