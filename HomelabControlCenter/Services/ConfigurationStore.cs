using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomelabControlCenter;

public sealed class ConfigurationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HomelabControlCenter");

    public static string ConfigurationPath => Path.Combine(DataDirectory, "app-config.json");

    public async Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(ConfigurationPath))
            return new AppConfiguration();

        await using var stream = File.OpenRead(ConfigurationPath);
        var configuration = await JsonSerializer.DeserializeAsync<AppConfiguration>(
            stream, JsonOptions, cancellationToken);
        return configuration ?? new AppConfiguration();
    }

    public async Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(DataDirectory);
        string tempPath = ConfigurationPath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, configuration, JsonOptions, cancellationToken);
        }

        File.Move(tempPath, ConfigurationPath, true);
    }

    public async Task ExportAsync(
        string path,
        PortableConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, configuration, JsonOptions, cancellationToken);
    }

    public async Task<PortableConfiguration> ImportAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var configuration = await JsonSerializer.DeserializeAsync<PortableConfiguration>(
            stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Plik konfiguracji jest pusty.");

        if (configuration.Version != 1)
            throw new InvalidDataException($"Nieobsługiwana wersja konfiguracji: {configuration.Version}.");

        configuration.Hosts ??= new List<ServerConfiguration>();
        foreach (var host in configuration.Hosts)
        {
            if (string.IsNullOrWhiteSpace(host.Name) ||
                string.IsNullOrWhiteSpace(host.IpAddress) ||
                string.IsNullOrWhiteSpace(host.Username))
            {
                throw new InvalidDataException("Każdy host musi mieć nazwę, adres i użytkownika.");
            }
        }

        return configuration;
    }
}
