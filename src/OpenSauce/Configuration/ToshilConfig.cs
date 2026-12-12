using Tomlyn;
using Tomlyn.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;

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
        return await ParseAsync(source, path);
    }

    public static async Task<ToshilConfig> LoadSourceAsync(string source, string path) =>
        await ParseAsync(source, path);

    private static async Task<ToshilConfig> ParseAsync(string source, string path)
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
                throw CreateSyntaxException(
                    source,
                    path,
                    "JSONC",
                    ex,
                    ex.LineNumber,
                    ex.BytePositionInLine,
                    zeroBasedLine: true,
                    zeroBasedColumn: true);
            }
        }
        else if (extension is ".csx")
        {
            root = await ParseCsxAsync(source, path);
        }
        else
        {
            TomlTable model;
            try { model = Toml.ToModel(source); }
            catch (Exception ex)
            {
                var match = Regex.Match(ex.Message, @"\((\d+),(\d+)\)");
                int? line = match.Success ? int.Parse(match.Groups[1].Value) : null;
                int? column = match.Success ? int.Parse(match.Groups[2].Value) : null;
                throw CreateSyntaxException(
                    source,
                    path,
                    "TOML",
                    ex,
                    line,
                    column,
                    zeroBasedLine: false,
                    zeroBasedColumn: false);
            }
            root = (IDictionary<string, object?>)(object)model;
        }

        var services = new List<ServiceConfig>();
        var diagnostics = new ValidationDiagnostics(source, path);
        foreach (var pair in root)
        {
            if (pair.Value is not IDictionary<string, object?> table)
                continue;
            if (!table.ContainsKey("cmd"))
                continue;

            var name = pair.Key;
            var errorCount = diagnostics.Count;
            var command = GetString(
                table,
                "cmd",
                "",
                $"{name}.cmd",
                diagnostics,
                out var commandValid);
            if (commandValid && string.IsNullOrWhiteSpace(command))
                diagnostics.Add($"{name}.cmd", $"Service '{name}' has an empty cmd.");

            var restart = GetString(
                table,
                "restart",
                "always",
                $"{name}.restart",
                diagnostics,
                out var restartValid).ToLowerInvariant();
            if (restartValid && restart is not ("always" or "on-failure" or "never"))
                diagnostics.Add(
                    $"{name}.restart",
                    $"Service '{name}': restart must be always, on-failure, or never.");

            var port = GetNullableInt(
                table,
                "port",
                $"{name}.port",
                diagnostics,
                out var portValid);
            if (portValid && port is < 1 or > 65535)
                diagnostics.Add(
                    $"{name}.port",
                    $"Service '{name}': port must be between 1 and 65535.");

            var healthPath = GetNullableString(
                table,
                "health",
                $"{name}.health",
                diagnostics,
                out var healthValid);
            if (healthValid && healthPath is not null && port is null)
                diagnostics.Add($"{name}.health", $"Service '{name}': health requires port.");
            if (healthValid && healthPath is not null && !healthPath.StartsWith('/'))
                diagnostics.Add(
                    $"{name}.health",
                    $"Service '{name}': health must be an absolute URL path beginning with '/'.");

            var workingDirectory = GetNullableString(
                table,
                "working_directory",
                $"{name}.working_directory",
                diagnostics,
                out var workingDirectoryValid);
            if (workingDirectory is not null)
            {
                if (workingDirectoryValid && string.IsNullOrWhiteSpace(workingDirectory))
                    diagnostics.Add(
                        $"{name}.working_directory",
                        $"Service '{name}': working_directory must not be empty.");

                var configDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? Environment.CurrentDirectory;
                workingDirectory = Path.GetFullPath(workingDirectory, configDirectory);
                if (workingDirectoryValid && !Directory.Exists(workingDirectory))
                    diagnostics.Add(
                        $"{name}.working_directory",
                        $"Service '{name}': working_directory does not exist: {workingDirectory}");
            }

            var healthFailures = GetInt(
                table,
                "health_failures",
                3,
                $"{name}.health_failures",
                diagnostics,
                out var healthFailuresValid);
            if (healthFailuresValid && healthFailures < 1)
                diagnostics.Add(
                    $"{name}.health_failures",
                    $"Service '{name}': health_failures must be at least 1.");

            var service = new ServiceConfig(
                name,
                command,
                port,
                restart,
                healthPath,
                ParseDurationOrDefault(
                    GetString(
                        table,
                        "ready_timeout",
                        "20s",
                        $"{name}.ready_timeout",
                        diagnostics,
                        out _),
                    $"{name}.ready_timeout",
                    diagnostics),
                ParseDurationOrDefault(
                    GetString(
                        table,
                        "health_interval",
                        "5s",
                        $"{name}.health_interval",
                        diagnostics,
                        out _),
                    $"{name}.health_interval",
                    diagnostics),
                healthFailures,
                ParseDurationOrDefault(
                    GetString(
                        table,
                        "stop_grace_period",
                        "10s",
                        $"{name}.stop_grace_period",
                        diagnostics,
                        out _),
                    $"{name}.stop_grace_period",
                    diagnostics),
                ReadEnvironment(table, name, diagnostics),
                workingDirectory);
            if (diagnostics.Count == errorCount)
                services.Add(service);
        }

        if (diagnostics.Count > 0)
            throw new ToshilValidationException(diagnostics.Format());
        if (services.Count == 0)
            throw new InvalidDataException("No services found. Define at least one [service-name] table with a cmd field.");
        if (services.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() != services.Count)
            throw new InvalidDataException("Duplicate service names are not allowed.");

        return new ToshilConfig { Services = services };
    }

    private static async Task<IDictionary<string, object?>> ParseCsxAsync(string source, string path)
    {
        try
        {
            var result = typeof(object).Assembly.Location.Length == 0
                ? await EvaluateCsxInSingleFileAsync(source)
                : await CSharpScript.EvaluateAsync<object?>(
                    source,
                    ScriptOptions.Default
                        .WithImports(
                            "System",
                            "System.Collections.Generic",
                            "System.IO",
                            "System.Linq",
                            "System.Text",
                            "System.Text.Json")
                        .WithReferences(GetMetadataReferences()));
            if (result is null)
                throw new InvalidDataException("CSX configuration returned null.");
            return ConvertCsxObject(result);
        }
        catch (CompilationErrorException ex)
        {
            throw CreateCsxSyntaxException(source, path, ex);
        }
        catch (Exception ex) when (
            ex is not ToshilSyntaxException
                and not ToshilCsxException)
        {
            throw new ToshilCsxException(
                $"{path}: error: failed to execute CSX configuration\n" +
                $"{path}: note: {ex.Message}",
                ex);
        }
    }

    private static async Task<object?> EvaluateCsxInSingleFileAsync(string source)
    {
        var parseOptions = CSharpParseOptions.Default.WithKind(SourceCodeKind.Script);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var root = (CompilationUnitSyntax)syntaxTree.GetRoot();
        var statements = root.Members
            .OfType<GlobalStatementSyntax>()
            .Select(globalStatement => globalStatement.Statement)
            .ToArray();
        if (statements.LastOrDefault() is ExpressionStatementSyntax expression)
        {
            statements[^1] = SyntaxFactory.ParseStatement(
                $"return {expression.Expression.ToFullString()};");
        }

        var body = string.Join("\n", statements.Select(statement => statement.ToFullString()));
        var usings = string.Join("\n", root.Usings.Select(usingDirective => usingDirective.ToFullString()));
        var wrapper = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Linq;
            using System.Text;
            using System.Text.Json;
            using System.Threading.Tasks;
            {{usings}}

            public static class OpenSauceCsxEntry
            {
                public static async Task<object?> Execute()
                {
            {{body}}
                }
            }
            """;

        var compilation = CSharpCompilation.Create(
            "OpenSauceCsx",
            [CSharpSyntaxTree.ParseText(wrapper)],
            GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitResult = compilation.Emit(stream);
        if (!emitResult.Success)
        {
            var diagnostics = string.Join(
                "\n",
                emitResult.Diagnostics
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.ToString()));
            throw new ToshilCsxException(
                $"CSX compilation failed:\n{diagnostics}",
                new InvalidOperationException(diagnostics));
        }

        stream.Position = 0;
        var assembly = AssemblyLoadContext.Default.LoadFromStream(stream);
        var execute = assembly
            .GetType("OpenSauceCsxEntry")?
            .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("CSX entry point was not generated.");
        var task = execute.Invoke(null, null) as Task<object?>
            ?? throw new InvalidOperationException("CSX entry point did not return a task.");
        return await task;
    }

    private static MetadataReference[] GetMetadataReferences()
    {
        var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrWhiteSpace(trustedPlatformAssemblies))
        {
            return trustedPlatformAssemblies
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => MetadataReference.CreateFromFile(path))
                .ToArray();
        }

        var runtimeDirectory = FindRuntimeDirectory();
        if (runtimeDirectory is not null)
        {
            return Directory
                .GetFiles(runtimeDirectory, "*.dll")
                .Select(path => MetadataReference.CreateFromFile(path))
                .ToArray();
        }

        return typeof(object).Assembly.Location is { Length: > 0 } coreLocation
            ? [MetadataReference.CreateFromFile(coreLocation)]
            : throw new InvalidOperationException(
                "Unable to locate runtime assemblies for CSX metadata references.");
    }

    private static string? FindRuntimeDirectory()
    {
        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        if (Directory.Exists(runtimeDirectory)
            && Directory.GetFiles(runtimeDirectory, "*.dll").Length > 0)
        {
            return runtimeDirectory;
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                var pathStart = line.IndexOf('/');
                if (pathStart < 0)
                    continue;
                var mappedPath = line[pathStart..].Split(' ', 2)[0];
                if (!mappedPath.EndsWith("libcoreclr.so", StringComparison.Ordinal))
                    continue;
                var directory = Path.GetDirectoryName(mappedPath);
                if (directory is not null
                    && Directory.GetFiles(directory, "*.dll").Length > 0)
                {
                    return directory;
                }
            }
        }

        var roots = new List<string>();
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot)
            roots.Add(dotnetRoot);
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } hostPath)
            roots.Add(Path.GetDirectoryName(hostPath) ?? "");
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(directory, "dotnet")))
                roots.Add(directory);
        }

        var version = Environment.Version.ToString(3);
        foreach (var root in roots.Distinct(StringComparer.Ordinal))
        {
            var directory = Path.Combine(
                root,
                "shared",
                "Microsoft.NETCore.App",
                version);
            if (Directory.Exists(directory)
                && Directory.GetFiles(directory, "*.dll").Length > 0)
                return directory;
        }

        return null;
    }

    private static ToshilSyntaxException CreateCsxSyntaxException(
        string source,
        string path,
        CompilationErrorException exception)
    {
        var diagnostics = exception.Diagnostics.ToArray();
        var sourceLines = source.ReplaceLineEndings("\n").Split('\n');
        var message =
            $"In file included from {path}:,\n" +
            $"                 from {path}:\n" +
            $"In instantiation of ‘CSX script {path}’:\n" +
            $"required from ‘{path}’";

        foreach (var diagnostic in diagnostics)
        {
            FileLinePositionSpan? span = diagnostic.Location.SourceTree is null
                ? null
                : diagnostic.Location.GetLineSpan();
            var line = (span?.StartLinePosition.Line ?? 0) + 1;
            var column = (span?.StartLinePosition.Character ?? 0) + 1;
            var sourceLine = sourceLines.ElementAtOrDefault(line - 1)?
                .TrimEnd('\r') ?? "";
            var caret = new string(' ', Math.Max(0, column - 1)) + "^";
            var diagnosticMessage = diagnostic.GetMessage();

            message +=
                $"\n{path}:{line}:{column}: error: {diagnostic.Id}: {diagnosticMessage}\n" +
                $"  {line} | {sourceLine}\n" +
                $"    | {caret}\n" +
                $"{path}:{line}:{column}: note: candidate: {diagnosticMessage}\n" +
                $"{path}:{line}:{column}: note: required from ‘{path}’";
        }

        message +=
            $"\n{path}:1:1: note: parser diagnostic: {exception.Message.ReplaceLineEndings(" ")}\n" +
            $"{path}:1:1: note: parser exception: {exception.GetType().FullName}\n" +
            $"{path}:1:1: note: source length: {source.Length} characters";

        if (exception.StackTrace is { } stackTrace)
        {
            foreach (var frame in stackTrace
                .ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                message += $"\n{path}:1:1: note: parser frame: {frame.Trim()}";
            }
        }

        return new ToshilSyntaxException(message, exception);
    }

    private static IDictionary<string, object?> ConvertCsxObject(object value)
    {
        if (value is not IDictionary dictionary)
            throw new InvalidDataException("CSX configuration root must be a dictionary.");

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Key is not string key)
                throw new InvalidDataException("CSX configuration service names must be strings.");
            result[key] = ConvertCsxValue(entry.Value);
        }
        return result;
    }

    private static object? ConvertCsxValue(object? value)
    {
        if (value is null)
            return null;
        if (value is IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary)
            {
                if (entry.Key is not string key)
                    throw new InvalidDataException("CSX configuration keys must be strings.");
                result[key] = ConvertCsxValue(entry.Value);
            }
            return result;
        }
        if (value is IEnumerable enumerable && value is not string)
            return enumerable.Cast<object?>().Select(ConvertCsxValue).ToArray();

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is string or decimal or DateTime or DateTimeOffset or Guid)
            return value;

        var properties = type
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.GetIndexParameters().Length == 0);
        var converted = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in properties)
            converted[property.Name] = ConvertCsxValue(property.GetValue(value));
        return converted;
    }

    private static ToshilSyntaxException CreateSyntaxException(
        string source,
        string path,
        string format,
        Exception exception,
        long? lineNumber,
        long? bytePosition,
        bool zeroBasedLine,
        bool zeroBasedColumn)
    {
        var line = lineNumber.HasValue
            ? (int)lineNumber.Value + (zeroBasedLine ? 1 : 0)
            : 1;
        var column = bytePosition.HasValue
            ? (int)bytePosition.Value + (zeroBasedColumn ? 1 : 0)
            : 1;
        var sourceLine = source
            .ReplaceLineEndings("\n")
            .Split('\n')
            .ElementAtOrDefault(line - 1)?
            .TrimEnd('\r') ?? "";
        var caret = new string(' ', Math.Max(0, column - 1)) + "^";

        var message =
            $"In file included from {path}:,\n" +
            $"                 from {path}:\n" +
            $"In instantiation of ‘{format} parser for {path}’:\n" +
            $"required from ‘{path}’\n" +
            $"{path}:{line}:{column}: error: invalid {format} syntax\n" +
            $"  {line} | {sourceLine}\n" +
            $"    | {caret}\n" +
            $"{path}:{line}:{column}: note: candidate: {exception.Message.ReplaceLineEndings(" ")}\n" +
            $"{path}:{line}:{column}: note: required from ‘{path}’\n" +
            $"{path}:{line}:{column}: note: parser diagnostic: {exception.Message.ReplaceLineEndings(" ")}\n" +
            $"{path}:{line}:{column}: note: parser exception: {exception.GetType().FullName}\n" +
            $"{path}:{line}:{column}: note: source length: {source.Length} characters";
        if (exception.StackTrace is { } stackTrace)
        {
            foreach (var frame in stackTrace
                .ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                message += $"\n{path}:{line}:{column}: note: parser frame: {frame.Trim()}";
            }
        }

        return new ToshilSyntaxException(message, exception);
    }

    private static Dictionary<string, string> ReadEnvironment(
        IDictionary<string, object?> table,
        string serviceName,
        ValidationDiagnostics diagnostics)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!table.TryGetValue("env", out var value))
            return result;
        if (value is not IDictionary<string, object?> env)
        {
            diagnostics.Add(
                $"{serviceName}.env",
                $"Service '{serviceName}': env must be a table.");
            return result;
        }
        foreach (var entry in env)
        {
            if (entry.Value is not string text)
                diagnostics.Add(
                    $"{serviceName}.env.{entry.Key}",
                    $"Service '{serviceName}': env.{entry.Key} must be a string.");
            else
                result[entry.Key] = text;
        }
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
            JsonValueKind.Number => element.TryGetInt64(out var integer)
                ? (object)integer
                : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => throw new InvalidDataException($"Unsupported JSON value: {element.ValueKind}.")
        };

    private static string GetString(
        IDictionary<string, object?> map,
        string key,
        string fallback,
        string field,
        ValidationDiagnostics diagnostics,
        out bool valid)
    {
        if (!map.TryGetValue(key, out var value))
        {
            valid = true;
            return fallback;
        }
        if (value is not string text)
        {
            diagnostics.Add(field, $"{field} must be a string.");
            valid = false;
            return fallback;
        }
        valid = true;
        return text;
    }

    private static string? GetNullableString(
        IDictionary<string, object?> map,
        string key,
        string field,
        ValidationDiagnostics diagnostics,
        out bool valid)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            valid = true;
            return null;
        }
        if (value is not string text)
        {
            diagnostics.Add(field, $"{field} must be a string or null.");
            valid = false;
            return null;
        }
        valid = true;
        return text;
    }

    private static int GetInt(
        IDictionary<string, object?> map,
        string key,
        int fallback,
        string field,
        ValidationDiagnostics diagnostics,
        out bool valid)
    {
        if (!map.TryGetValue(key, out var value))
        {
            valid = true;
            return fallback;
        }
        if (!TryGetInteger(value, out var parsed))
        {
            diagnostics.Add(field, $"{field} must be an integer.");
            valid = false;
            return fallback;
        }
        valid = true;
        return parsed;
    }

    private static int? GetNullableInt(
        IDictionary<string, object?> map,
        string key,
        string field,
        ValidationDiagnostics diagnostics,
        out bool valid)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            valid = true;
            return null;
        }
        if (!TryGetInteger(value, out var parsed))
        {
            diagnostics.Add(field, $"{field} must be an integer or null.");
            valid = false;
            return null;
        }
        valid = true;
        return parsed;
    }

    private static bool TryGetInteger(object? value, out int parsed)
    {
        if (value is int integer)
        {
            parsed = integer;
            return true;
        }
        if (value is long longValue && longValue is >= int.MinValue and <= int.MaxValue)
        {
            parsed = (int)longValue;
            return true;
        }
        parsed = default;
        return false;
    }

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

    private static TimeSpan ParseDurationOrDefault(
        string value,
        string field,
        ValidationDiagnostics diagnostics)
    {
        try
        {
            return ParseDuration(value, field);
        }
        catch (InvalidDataException ex)
        {
            diagnostics.Add(field, ex.Message);
            return TimeSpan.Zero;
        }
    }

}

internal sealed class ValidationDiagnostics
{
    private readonly string _source;
    private readonly string _path;
    private readonly List<ValidationDiagnostic> _diagnostics = [];

    public ValidationDiagnostics(string source, string path)
    {
        _source = source;
        _path = path;
    }

    public int Count => _diagnostics.Count;

    public void Add(string field, string message)
    {
        var key = field[(field.LastIndexOf('.') + 1)..];
        var extension = Path.GetExtension(_path).ToLowerInvariant();
        var pattern = extension is ".json" or ".jsonc"
            ? $@"(?<key>""{Regex.Escape(key)}"")\s*:"
            : extension is ".csx"
                ? $@"(?m)^[ \t]*\[\s*(?<key>[""']{Regex.Escape(key)}[""'])\s*\]\s*="
                : $@"(?m)^[ \t]*(?<key>{Regex.Escape(key)})\s*=";
        var match = Regex.Match(_source, pattern);
        var line = 1;
        var column = 1;
        if (match.Success)
        {
            var keyIndex = match.Groups["key"].Index;
            line = _source[..keyIndex].Count(character => character == '\n') + 1;
            var lineStart = _source.LastIndexOf('\n', keyIndex - 1) + 1;
            column = keyIndex - lineStart + 1;
        }
        _diagnostics.Add(new ValidationDiagnostic(field, message, line, column));
    }

    public string Format()
    {
        var sourceLines = _source.ReplaceLineEndings("\n").Split('\n');
        return string.Join("\n", _diagnostics.Select(diagnostic =>
        {
            var sourceLine = sourceLines.ElementAtOrDefault(diagnostic.Line - 1)?
                .TrimEnd('\r') ?? "";
            var caret = new string(' ', Math.Max(0, diagnostic.Column - 1)) + "^";
            return
                $"{_path}:{diagnostic.Line}:{diagnostic.Column}: error: {diagnostic.Message}\n" +
                $"  {diagnostic.Line} | {sourceLine}\n" +
                $"    | {caret}";
        }));
    }
}

internal sealed record ValidationDiagnostic(
    string Field,
    string Message,
    int Line,
    int Column);

internal sealed class ToshilValidationException(string message)
    : Exception(message);

internal sealed class ToshilSyntaxException(string message, Exception innerException)
    : Exception(message, innerException);

internal sealed class ToshilCsxException(string message, Exception innerException)
    : Exception(message, innerException);
