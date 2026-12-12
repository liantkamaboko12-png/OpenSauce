using System.Text.Json;

namespace OpenSauce.Configuration;

public sealed class ActiveConfigStore
{
    private static readonly string[] SupportedExtensions = [".toml", ".json", ".jsonc", ".csx"];
    private readonly string _directory;
    private readonly string _metadataPath;

    public ActiveConfigStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
        _metadataPath = Path.Combine(_directory, "active-config.json");
    }

    public string DefaultConfigPath => Path.Combine(_directory, "active.toshil.toml");

    public ActiveConfig? Current { get; private set; }

    public async Task<ActiveConfig?> LoadAsync()
    {
        if (!File.Exists(_metadataPath))
            return null;

        var metadata = JsonSerializer.Deserialize<ConfigMetadata>(
            await File.ReadAllTextAsync(_metadataPath))
            ?? throw new InvalidDataException("Active config metadata is empty.");
        if (!SupportedExtensions.Contains(Path.GetExtension(metadata.FileName), StringComparer.OrdinalIgnoreCase)
            || !Path.GetFileName(metadata.FileName).Equals(metadata.FileName, StringComparison.Ordinal))
            throw new InvalidDataException("Active config metadata contains an invalid file name.");
        if (!Path.IsPathFullyQualified(metadata.SourcePath))
            throw new InvalidDataException("Active config metadata contains an invalid source path.");

        var storedPath = Path.Combine(_directory, metadata.FileName);
        if (!File.Exists(storedPath))
            throw new FileNotFoundException($"Active config file not found: {storedPath}");
        var source = await File.ReadAllTextAsync(storedPath);
        var config = await ToshilConfig.LoadSourceAsync(source, metadata.SourcePath);
        Current = new ActiveConfig(config, storedPath, metadata.SourcePath);
        return Current;
    }

    public async Task<ActiveConfig> SaveAsync(string source, string extension, string sourcePath)
    {
        extension = extension.ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension, StringComparer.Ordinal))
            throw new InvalidDataException($"Unsupported config format: {extension}");

        sourcePath = Path.GetFullPath(sourcePath);
        var storedPath = Path.Combine(_directory, $"active.toshil{extension}");
        var config = await ToshilConfig.LoadSourceAsync(source, sourcePath);
        Directory.CreateDirectory(_directory);

        var tempPath = storedPath + $".{Guid.NewGuid():N}.tmp";
        var metadataTempPath = _metadataPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, source);
            File.Move(tempPath, storedPath, overwrite: true);

            var metadata = new ConfigMetadata(Path.GetFileName(storedPath), sourcePath);
            await File.WriteAllTextAsync(metadataTempPath, JsonSerializer.Serialize(metadata));
            File.Move(metadataTempPath, _metadataPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            if (File.Exists(metadataTempPath)) File.Delete(metadataTempPath);
        }

        Current = new ActiveConfig(config, storedPath, sourcePath);
        return Current;
    }

    private sealed record ConfigMetadata(string FileName, string SourcePath);
}

public sealed record ActiveConfig(ToshilConfig Config, string StoredPath, string SourcePath);
