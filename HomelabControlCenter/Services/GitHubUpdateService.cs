using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomelabControlCenter;

public sealed class GitHubUpdateService : IDisposable
{
    private const string RepositoryOwner = "DevLabStudy";
    private const string RepositoryName = "HomelabControlCenter";
    private readonly HttpClient _httpClient;

    public GitHubUpdateService()
    {
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri("https://api.github.com/"),
            Timeout = TimeSpan.FromSeconds(20)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("HomelabControlCenter", "1.1.1"));
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _httpClient.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 1, 1);

    public async Task<UpdateCheckResult> CheckAsync(
        bool includePrereleases = false,
        CancellationToken cancellationToken = default)
    {
        GitHubRelease? release;
        if (includePrereleases)
        {
            using var response = await _httpClient.GetAsync(
                $"repos/{RepositoryOwner}/{RepositoryName}/releases?per_page=20",
                cancellationToken);
            await EnsureSuccessAsync(response, cancellationToken);
            var releases = await ReadJsonAsync<List<GitHubRelease>>(response, cancellationToken);
            release = releases.FirstOrDefault(item => !item.Draft);
        }
        else
        {
            using var response = await _httpClient.GetAsync(
                $"repos/{RepositoryOwner}/{RepositoryName}/releases/latest",
                cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new UpdateCheckResult(false, null, CurrentVersion);
            await EnsureSuccessAsync(response, cancellationToken);
            release = await ReadJsonAsync<GitHubRelease>(response, cancellationToken);
        }

        if (release == null || !TryParseVersion(release.TagName, out var availableVersion))
            throw new InvalidOperationException("GitHub zwrócił wydanie bez poprawnej wersji.");

        return new UpdateCheckResult(availableVersion > CurrentVersion, release, CurrentVersion);
    }

    public async Task<string> DownloadAndVerifyAsync(
        GitHubRelease release,
        CancellationToken cancellationToken = default)
    {
        var installer = release.Assets.FirstOrDefault(asset =>
            asset.Name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase) &&
            asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase));
        var checksumFile = release.Assets.FirstOrDefault(asset =>
            asset.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        if (installer == null || checksumFile == null)
            throw new InvalidOperationException(
                "Wydanie nie zawiera instalatora win-x64 Setup.exe oraz pliku SHA256SUMS.txt.");

        string directory = Path.Combine(
            Path.GetTempPath(),
            "HomelabControlCenter",
            Regex.Replace(release.TagName, @"[^A-Za-z0-9._-]", "_"));
        Directory.CreateDirectory(directory);
        string installerPath = Path.Combine(directory, installer.Name);
        string expectedHash = await GetExpectedHashAsync(checksumFile, installer.Name, cancellationToken);

        using (var response = await _httpClient.GetAsync(
            installer.BrowserDownloadUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken))
        {
            await EnsureSuccessAsync(response, cancellationToken);
            await using var destination = new FileStream(
                installerPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await response.Content.CopyToAsync(destination, cancellationToken);
        }

        long actualSize = new FileInfo(installerPath).Length;
        if (actualSize != installer.Size)
        {
            File.Delete(installerPath);
            throw new InvalidDataException(
                $"Rozmiar instalatora nie zgadza się z GitHub: oczekiwano {installer.Size} B, pobrano {actualSize} B.");
        }

        await using (var stream = new FileStream(
            installerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
        {
            byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
            string actualHash = Convert.ToHexString(hash);
            if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedHash),
                hash))
            {
                File.Delete(installerPath);
                throw new InvalidDataException(
                    $"Suma SHA-256 instalatora jest niepoprawna (oczekiwano {expectedHash}, otrzymano {actualHash}).");
            }
        }

        return installerPath;
    }

    public static void StartElevatedInstaller(string installerPath)
    {
        if (!File.Exists(installerPath))
            throw new FileNotFoundException("Nie znaleziono zweryfikowanego instalatora.", installerPath);

        _ = Process.Start(new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
            UseShellExecute = true,
            Verb = "runas"
        }) ?? throw new InvalidOperationException("Nie udało się uruchomić instalatora aktualizacji.");
    }

    private async Task<string> GetExpectedHashAsync(
        GitHubAsset checksumAsset,
        string installerName,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            checksumAsset.BrowserDownloadUrl, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        foreach (string line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(
                line.Trim(),
                @"^(?<hash>[0-9A-Fa-f]{64})\s+\*?(?<name>.+)$");
            if (match.Success &&
                string.Equals(match.Groups["name"].Value.Trim(), installerName, StringComparison.OrdinalIgnoreCase))
                return match.Groups["hash"].Value.ToUpperInvariant();
        }

        throw new InvalidDataException("SHA256SUMS.txt nie zawiera sumy dla instalatora.");
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(value))
            return false;
        string candidate = value.TrimStart('v', 'V').Split('-', 2)[0];
        return Version.TryParse(candidate, out version!);
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(
            stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
            cancellationToken)
            ?? throw new InvalidDataException("GitHub zwrócił pustą odpowiedź.");
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new HttpRequestException(
            $"GitHub API zwróciło HTTP {(int)response.StatusCode}: {body}", null, response.StatusCode);
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    GitHubRelease? Release,
    Version CurrentVersion);

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; set; } = string.Empty;
    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; set; } = string.Empty;
    [JsonPropertyName("draft")]
    public bool Draft { get; set; }
    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }
    public List<GitHubAsset> Assets { get; set; } = new();
}

public sealed class GitHubAsset
{
    public string Name { get; set; } = string.Empty;
    public long Size { get; set; }
    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;
}
