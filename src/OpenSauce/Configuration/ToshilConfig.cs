using Tomlyn;
using Tomlyn.Model;
using System.Text.Json;

namespace OpenSauce.Configuration;

public sealed class ToshilConfig
{
    public IReadOnlyList<ServiceConfig> Services { get; private init; } = [];

    public static ToshilConfig Empty { get; } = new();

    public static async Task<ToshilConfig> LoadAsync(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Configuration file not found: {path}");

        var source = await File.ReadAllTextAsync(path);
        return Parse(source, path);
    }

    public static Task<ToshilConfig> LoadSourceAsync(string source, string path) =>
        Task.FromResult(Parse(source, path));

    private static ToshilConfig Parse(string source, string path)
    {
        IDictionary<string, object?> root;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".json" or ".jsonc")
        {
            try
            {
                using var document = JsonDocument.Parse(source, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("root must be a JSON object.");
                root = ConvertJsonObject(document.RootElement);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Invalid JSONC: {ex.Message}", ex);
            }
        }
        else
        {
            TomlTable model;
            try { model = Toml.ToModel(source); }
            catch (Exception ex) { throw new InvalidDataException($"Invalid TOML: {ex.Message}", ex); }
            root = (IDictionary<string, object?>)(object)model;
        }

        var services = new List<ServiceConfig>();
        foreach (var pair in root)
        {
            if (pair.Value is not IDictionary<string, object?> table)
                continue;
            if (!table.ContainsKey("cmd"))
                continue;

            var name = pair.Key;
            var command = GetString(table, "cmd", "");
            if (string.IsNullOrWhiteSpace(command))
                throw new InvalidDataException($"Service '{name}' has an empty cmd.");

            var restart = GetString(table, "restart", "always").ToLowerInvariant();
            if (restart is not ("always" or "on-failure" or "never"))
                throw new InvalidDataException($"Service '{name}': restart must be always, on-failure, or never.");

            var port = GetNullableInt(table, "port");
            if (port is < 1 or > 65535)
                throw new InvalidDataException($"Service '{name}': port must be between 1 and 65535.");

            var healthPath = GetNullableString(table, "health");
            if (healthPath is not null && port is null)
                throw new InvalidDataException($"Service '{name}': health requires port.");
            if (healthPath is not null && !healthPath.StartsWith('/'))
                throw new InvalidDataException($"Service '{name}': health must be an absolute URL path beginning with '/'.");

            var workingDirectory = GetNullableString(table, "working_directory");
            if (workingDirectory is not null)
            {
                if (string.IsNullOrWhiteSpace(workingDirectory))
                    throw new InvalidDataException($"Service '{name}': working_directory must not be empty.");

                var configDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? Environment.CurrentDirectory;
                workingDirectory = Path.GetFullPath(workingDirectory, configDirectory);
                if (!Directory.Exists(workingDirectory))
                    throw new InvalidDataException($"Service '{name}': working_directory does not exist: {workingDirectory}");
            }

            var healthFailures = GetInt(table, "health_failures", 3);
            if (healthFailures < 1)
                throw new InvalidDataException($"Service '{name}': health_failures must be at least 1.");

            services.Add(new ServiceConfig(
                name,
                command,
                port,
                restart,
                healthPath,
                ParseDuration(GetString(table, "ready_timeout", "20s"), $"{name}.ready_timeout"),
                ParseDuration(GetString(table, "health_interval", "5s"), $"{name}.health_interval"),
                healthFailures,
                ParseDuration(GetString(table, "stop_grace_period", "10s"), $"{name}.stop_grace_period"),
                ReadEnvironment(table),
                workingDirectory));
        }

        if (services.Count == 0)
            throw new InvalidDataException("No services found. Define at least one [service-name] table with a cmd field.");
        if (services.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() != services.Count)
            throw new InvalidDataException("Duplicate service names are not allowed.");

        return new ToshilConfig { Services = services };
    }

    private static Dictionary<string, string> ReadEnvironment(IDictionary<string, object?> table)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!table.TryGetValue("env", out var value) || value is not IDictionary<string, object?> env)
            return result;
        foreach (var entry in env)
            result[entry.Key] = Convert.ToString(entry.Value) ?? "";
        return result;
    }

    private static Dictionary<string, object?> ConvertJsonObject(JsonElement element)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            result[property.Name] = ConvertJsonValue(property.Value);
        return result;
    }

    private static object? ConvertJsonValue(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => ConvertJsonObject(element),
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonValue).ToArray(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var integer) ? integer : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => throw new InvalidDataException($"Unsupported JSON value: {element.ValueKind}.")
        };

    private static string GetString(IDictionary<string, object?> map, string key, string fallback) =>
        map.TryGetValue(key, out var value) ? Convert.ToString(value) ?? fallback : fallback;
    private static string? GetNullableString(IDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) ? Convert.ToString(value) : null;
    private static int GetInt(IDictionary<string, object?> map, string key, int fallback) =>
        map.TryGetValue(key, out var value) && int.TryParse(Convert.ToString(value), out var parsed) ? parsed : fallback;
    private static int? GetNullableInt(IDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) && int.TryParse(Convert.ToString(value), out var parsed) ? parsed : null;

    private static TimeSpan ParseDuration(string value, string field)
    {
        var text = value.Trim().ToLowerInvariant();
        double multiplier;
        if (text.EndsWith("ms")) { multiplier = 0.001; text = text[..^2]; }
        else if (text.EndsWith('s')) { multiplier = 1; text = text[..^1]; }
        else if (text.EndsWith('m')) { multiplier = 60; text = text[..^1]; }
        else if (text.EndsWith('h')) { multiplier = 3600; text = text[..^1]; }
        else throw new InvalidDataException($"{field}: duration must use ms, s, m, or h (example: '20s').");
        if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            throw new InvalidDataException($"{field}: invalid positive duration '{value}'.");
        return TimeSpan.FromSeconds(amount * multiplier);
    }
}
