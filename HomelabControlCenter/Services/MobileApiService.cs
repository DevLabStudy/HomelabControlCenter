using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HomelabControlCenter;

public sealed class MobileApiService : IAsyncDisposable
{
    private const string CertificateFriendlyName = "Homelab Control Center Mobile API";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly Func<IReadOnlyList<MobileHostStatus>> _hosts;
    private readonly Func<IReadOnlyList<MobileServiceStatus>> _services;
    private readonly Func<IReadOnlyList<MobileEvent>> _events;
    private readonly Func<string, string, CancellationToken, Task<MobileExecResult>>? _execHost;
    private readonly Func<string, string?, CancellationToken, Task<MobileWolResult>>? _wakeHost;
    private readonly Func<CancellationToken, Task<MobileDockerSnapshot>>? _getDocker;
    private readonly Func<string, string, CancellationToken, Task>? _dockerAction;
    private readonly List<WebSocket> _webSockets = new();
    private readonly object _sync = new();
    private WebApplication? _application;
    private X509Certificate2? _certificate;
    private string? _pairingToken;
    private DateTimeOffset _pairingExpiresAt;
    private DateTimeOffset _lastSeenPersistedAt = DateTimeOffset.MinValue;
    private List<PairedMobileDevice> _devices = new();

    public MobileApiService(
        Func<IReadOnlyList<MobileHostStatus>> hosts,
        Func<IReadOnlyList<MobileServiceStatus>> services,
        Func<IReadOnlyList<MobileEvent>> events,
        Func<string, string, CancellationToken, Task<MobileExecResult>>? execHost = null,
        Func<string, string?, CancellationToken, Task<MobileWolResult>>? wakeHost = null,
        Func<CancellationToken, Task<MobileDockerSnapshot>>? getDocker = null,
        Func<string, string, CancellationToken, Task>? dockerAction = null)
    {
        _hosts = hosts;
        _services = services;
        _events = events;
        _execHost = execHost;
        _wakeHost = wakeHost;
        _getDocker = getDocker;
        _dockerAction = dockerAction;
    }

    public bool IsRunning => _application != null;
    public int Port { get; private set; } = 8443;
    public string HostAddress { get; private set; } = "127.0.0.1";
    public string CertificateFingerprint => _certificate == null
        ? string.Empty
        : Convert.ToHexString(SHA256.HashData(_certificate.Export(X509ContentType.Cert)));
    public DateTimeOffset PairingExpiresAt => _pairingExpiresAt;
    public string? ActivePairingToken =>
        _pairingToken != null && DateTimeOffset.UtcNow <= _pairingExpiresAt
            ? _pairingToken
            : null;
    public DateTimeOffset? CertificateExpiresAt => _certificate?.NotAfter;
    public IReadOnlyList<PairedMobileDevice> Devices
    {
        get
        {
            lock (_sync)
                return _devices.ToList();
        }
    }

    public event Action? DevicesChanged;

    public async Task StartAsync(
        int port,
        string hostAddress,
        CancellationToken cancellationToken = default)
    {
        await StopAsync();
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port musi być z zakresu 1024–65535.");
        if (!IPAddress.TryParse(hostAddress, out var advertisedAddress) ||
            advertisedAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            !IsLocalAddress(advertisedAddress))
        {
            throw new ArgumentException(
                "Nie znaleziono skonfigurowanego adresu IPv4 na aktywnym interfejsie LAN.",
                nameof(hostAddress));
        }

        Port = port;
        HostAddress = advertisedAddress.ToString();
        _certificate = GetOrCreateCertificate(advertisedAddress);
        var loadedDevices = await LoadDevicesAsync(cancellationToken);
        lock (_sync)
            _devices = loadedDevices;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = ConfigurationStore.DataDirectory
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ConfigureEndpointDefaults(endpoint =>
                endpoint.Protocols = HttpProtocols.Http1);
            options.ListenAnyIP(port, listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = _certificate;
                https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
            }));
        });

        var application = builder.Build();
        application.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });

        application.MapGet("/api/v1/health", () => Results.Json(new
        {
            status = "ok",
            app = "HomelabControlCenter",
            version = typeof(MobileApiService).Assembly.GetName().Version?.ToString() ?? "1.0"
        }));

        application.MapPost("/api/v1/pair", PairAsync);
        application.MapGet("/api/v1/hosts", (HttpRequest request) =>
            AuthorizeResponse(request, () => Results.Json(new { hosts = _hosts() })));
        application.MapGet("/api/v1/services", (HttpRequest request) =>
            AuthorizeResponse(request, () => Results.Json(new { services = _services() })));
        application.MapGet("/api/v1/events", (HttpRequest request) =>
            AuthorizeResponse(request, () => Results.Json(new { events = _events() })));

        application.MapPost("/api/v1/hosts/{id}/exec", async (
            HttpRequest request,
            string id,
            ExecCommandRequest body,
            CancellationToken ct) =>
        {
            return await AuthorizeAsync(request, async _ =>
            {
                if (_execHost == null)
                    return Results.Json(new { error = "Zdalny terminal SSH nie jest skonfigurowany." }, statusCode: 501);
                string command = body?.Command?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(command) || command.Length > 500 || command.Any(c => char.IsControl(c) && c != '\t'))
                    return Results.Json(new { error = "Nieprawidłowe polecenie (maks. 500 znaków)." }, statusCode: 400);
                try
                {
                    var result = await _execHost(Uri.UnescapeDataString(id), command, ct);
                    return Results.Json(result);
                }
                catch (KeyNotFoundException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 404);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 400);
                }
            });
        });

        application.MapPost("/api/v1/hosts/{id}/wol", async (
            HttpRequest request,
            string id,
            CancellationToken ct) =>
        {
            return await AuthorizeAsync(request, async _ =>
            {
                if (_wakeHost == null)
                    return Results.Json(new { error = "Wake-on-LAN nie jest skonfigurowany." }, statusCode: 501);
                try
                {
                    string? macOverride = null;
                    if (request.ContentLength is > 0 && request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        var wolBody = await JsonSerializer.DeserializeAsync<WolCommandRequest>(request.Body, JsonOptions, ct);
                        macOverride = wolBody?.MacAddress;
                    }
                    var result = await _wakeHost(Uri.UnescapeDataString(id), macOverride, ct);
                    return Results.Json(result);
                }
                catch (KeyNotFoundException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 404);
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 400);
                }
            });
        });

        application.MapGet("/api/v1/docker/containers", async (
            HttpRequest request,
            CancellationToken ct) =>
        {
            return await AuthorizeAsync(request, async _ =>
            {
                if (_getDocker == null)
                    return Results.Json(new { connected = false, containers = _services() });
                var snapshot = await _getDocker(ct);
                return Results.Json(snapshot);
            });
        });

        application.MapPost("/api/v1/docker/containers/{id}/{action}", async (
            HttpRequest request,
            string id,
            string action,
            CancellationToken ct) =>
        {
            return await AuthorizeAsync(request, async _ =>
            {
                if (_dockerAction == null)
                    return Results.Json(new { error = "Sterowanie Docker/Orbit nie jest skonfigurowane." }, statusCode: 501);
                string normalized = action.Trim().ToLowerInvariant();
                if (normalized is not ("start" or "stop" or "restart"))
                    return Results.Json(new { error = "Dozwolone akcje: start, stop, restart." }, statusCode: 400);
                try
                {
                    await _dockerAction(Uri.UnescapeDataString(id), normalized, ct);
                    return Results.Json(new { ok = true, id, action = normalized });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Json(new { error = ex.Message }, statusCode: 400);
                }
            });
        });
        application.MapGet("/api/v1/devices", (HttpRequest request) =>
            AuthorizeResponse(request, () =>
            {
                object snapshot;
                lock (_sync)
                {
                    snapshot = _devices.Select(device => new
                    {
                        device.Id,
                        device.Name,
                        device.PairedAt,
                        device.LastSeenAt
                    }).ToList();
                }
                return Results.Json(new { devices = snapshot });
            }));
        application.MapDelete("/api/v1/devices/{id}", async (HttpRequest request, string id) =>
        {
            return await AuthorizeAsync(request, async device =>
            {
                if (!string.Equals(device.Id, id, StringComparison.Ordinal))
                    return Results.Json(new { error = "Nie można unieważnić innego urządzenia." }, statusCode: 403);
                await RevokeDeviceInternalAsync(id);
                return Results.Json(new { revoked = true });
            });
        });
        application.Map("/api/v1/ws", HandleWebSocketAsync);

        _application = application;
        try
        {
            await _application.StartAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            await StopAsync();
            throw new InvalidOperationException(
                $"Nie można uruchomić HTTPS na porcie {port}. Port może być zajęty albo Windows blokuje nasłuch.", ex);
        }
    }

    public async Task StopAsync()
    {
        var application = _application;
        _application = null;
        if (application != null)
            await application.DisposeAsync();

        _certificate?.Dispose();
        _certificate = null;
        lock (_sync)
            _webSockets.Clear();
    }

    public MobilePairingPayload GeneratePairingPayload()
    {
        if (!IsRunning)
            throw new InvalidOperationException("Serwer mobilny nie jest uruchomiony.");
        if (string.IsNullOrWhiteSpace(HostAddress) ||
            Port is < 1024 or > 65535 ||
            CertificateFingerprint.Length != 64)
            throw new InvalidOperationException("Dane serwera mobilnego są niespójne; uruchom serwer ponownie.");

        _pairingToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _pairingExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        return new MobilePairingPayload
        {
            Version = 1,
            App = "HomelabControlCenter",
            Host = HostAddress,
            Port = Port,
            Tls = true,
            Token = _pairingToken,
            Fingerprint = CertificateFingerprint,
            ExpiresAt = _pairingExpiresAt.ToString("O")
        };
    }

    public async Task RevokeDeviceAsync(string deviceId)
    {
        await RevokeDeviceInternalAsync(deviceId);
        DevicesChanged?.Invoke();
    }

    public async Task BroadcastEventAsync(MobileEvent appEvent, CancellationToken cancellationToken = default)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "event",
            @event = appEvent
        }, JsonOptions);

        WebSocket[] sockets;
        lock (_sync)
            sockets = _webSockets.Where(socket => socket.State == WebSocketState.Open).ToArray();

        foreach (var socket in sockets)
        {
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
            }
            catch (WebSocketException)
            {
                lock (_sync)
                    _webSockets.Remove(socket);
            }
        }
    }

    private async Task<IResult> PairAsync(HttpContext context, PairingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || string.IsNullOrWhiteSpace(request.DeviceName))
            return Results.Json(new { error = "Wymagane pola: token i deviceName." }, statusCode: 400);

        if (_pairingToken == null ||
            DateTimeOffset.UtcNow > _pairingExpiresAt ||
            !CryptographicEquals(_pairingToken, request.Token))
        {
            return Results.Json(new { error = "Token parowania jest nieprawidłowy lub wygasł." }, statusCode: 401);
        }

        string accessToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var device = new PairedMobileDevice
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = request.DeviceName.Trim()[..Math.Min(request.DeviceName.Trim().Length, 80)],
            TokenHash = HashToken(accessToken),
            PairedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        lock (_sync)
            _devices.Add(device);
        try
        {
            await SaveDevicesAsync();
        }
        catch
        {
            lock (_sync)
                _devices.Remove(device);
            throw;
        }

        // Unieważnij token dopiero po udanym zapisie urządzenia na dysk.
        _pairingToken = null;
        DevicesChanged?.Invoke();

        return Results.Json(new
        {
            accessToken,
            tokenType = "Bearer",
            deviceId = device.Id,
            pairedAt = device.PairedAt
        });
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!TryAuthorize(context.Request, out _))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        lock (_sync)
            _webSockets.Add(socket);

        var buffer = new byte[1024];
        try
        {
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
            }
        }
        catch (WebSocketException)
        {
            // Klient rozłączył się bez ramki zamknięcia.
        }
        catch (OperationCanceledException)
        {
            // Zamknięcie serwera lub przerwane żądanie.
        }
        finally
        {
            lock (_sync)
                _webSockets.Remove(socket);
        }
    }

    private IResult AuthorizeResponse(HttpRequest request, Func<IResult> action)
    {
        if (!TryAuthorize(request, out _))
            return Results.Json(new { error = "Wymagany poprawny token Bearer." }, statusCode: 401);
        return action();
    }

    private async Task<IResult> AuthorizeAsync(
        HttpRequest request,
        Func<PairedMobileDevice, Task<IResult>> action)
    {
        if (!TryAuthorize(request, out var device))
            return Results.Json(new { error = "Wymagany poprawny token Bearer." }, statusCode: 401);
        return await action(device!);
    }

    private bool TryAuthorize(HttpRequest request, out PairedMobileDevice? device)
    {
        device = null;
        string header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string hash = HashToken(header[prefix.Length..].Trim());
        byte[] hashBytes = Convert.FromHexString(hash);
        bool shouldPersistLastSeen = false;
        lock (_sync)
        {
            device = _devices.FirstOrDefault(candidate =>
                !string.IsNullOrWhiteSpace(candidate.TokenHash) &&
                CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(candidate.TokenHash),
                    hashBytes));
            if (device == null)
                return false;

            device.LastSeenAt = DateTimeOffset.UtcNow;
            if ((device.LastSeenAt - _lastSeenPersistedAt) >= TimeSpan.FromSeconds(60))
            {
                _lastSeenPersistedAt = device.LastSeenAt;
                shouldPersistLastSeen = true;
            }
        }
        if (shouldPersistLastSeen)
            _ = SaveDevicesSafelyAsync();
        return true;
    }

    private async Task RevokeDeviceInternalAsync(string deviceId)
    {
        int removed;
        lock (_sync)
            removed = _devices.RemoveAll(device => string.Equals(device.Id, deviceId, StringComparison.Ordinal));
        if (removed > 0)
            await SaveDevicesAsync();
    }

    private async Task SaveDevicesSafelyAsync()
    {
        try
        {
            await SaveDevicesAsync();
        }
        catch
        {
            // Zapis znacznika LastSeenAt nie powinien przerywać obsługi żądania API.
        }
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool CryptographicEquals(string left, string right)
    {
        byte[] leftBytes = Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
            CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static X509Certificate2 GetOrCreateCertificate(IPAddress hostAddress)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        var existing = store.Certificates
            .Find(X509FindType.FindByTimeValid, DateTime.Now, false)
            .Cast<X509Certificate2>()
            .FirstOrDefault(certificate =>
                certificate.FriendlyName == CertificateFriendlyName &&
                certificate.HasPrivateKey &&
                certificate.NotAfter > DateTime.Now.AddMonths(1) &&
                CertificateHasRequiredKeyUsage(certificate) &&
                CertificateContainsIpAddress(certificate, hostAddress));
        if (existing != null)
            return new X509Certificate2(existing);

        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            "CN=Homelab Control Center",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        request.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("homelab-control-center.local");
        var localIps = GetLocalIpv4Addresses();
        foreach (var address in localIps)
            san.AddIpAddress(address);
        if (!localIps.Contains(hostAddress))
            san.AddIpAddress(hostAddress);
        request.CertificateExtensions.Add(san.Build());

        using var created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(2));
        // Re-import from PKCS#12 with UserKeySet | PersistKeySet so Windows Schannel has a non-ephemeral private key.
        byte[] pfxBytes = created.Export(X509ContentType.Pkcs12);
        var persisted = X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            ReadOnlySpan<char>.Empty,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
        persisted.FriendlyName = CertificateFriendlyName;
        store.Add(persisted);
        return persisted;
    }

    private static bool CertificateHasRequiredKeyUsage(X509Certificate2 certificate)
    {
        var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage == null)
            return false;
        return keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) &&
               keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.KeyEncipherment);
    }

    private static HashSet<IPAddress> GetLocalIpv4Addresses()
    {
        var addresses = new HashSet<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(unicast.Address))
                {
                    addresses.Add(unicast.Address);
                }
            }
        }
        foreach (var address in Dns.GetHostAddresses(Dns.GetHostName())
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)))
        {
            addresses.Add(address);
        }
        return addresses;
    }

    private static bool IsLocalAddress(IPAddress address) =>
        GetLocalIpv4Addresses().Contains(address);

    private static bool CertificateContainsIpAddress(X509Certificate2 certificate, IPAddress address)
    {
        var extension = certificate.Extensions
            .OfType<X509Extension>()
            .FirstOrDefault(item => item.Oid?.Value == "2.5.29.17");
        if (extension == null)
            return false;

        if (extension is X509SubjectAlternativeNameExtension sanExtension)
            return sanExtension.EnumerateIPAddresses().Contains(address);

        string target = Regex.Escape(address.ToString());
        string formatted = extension.Format(true);
        // Wymagaj dokładnej granicy adresu IP (aby 192.168.1.1 nie pasowało do 192.168.1.10).
        return Regex.IsMatch(
            formatted,
            $@"(?:IP Address|Adres IP)\s*[:=]\s*{target}(?![0-9.])",
            RegexOptions.IgnoreCase);
    }

    public string GetDiagnostics()
    {
        if (!IsRunning)
            return $"Serwer mobilny zatrzymany.\nWskazówka: po uruchomieniu sprawdź zaporę Windows (profil Private, TCP {Port}).";

        int deviceCount;
        lock (_sync)
            deviceCount = _devices.Count;

        string expiry = _certificate == null
            ? "brak"
            : $"{_certificate.NotAfter:yyyy-MM-dd}";
        return string.Join("\n", new[]
        {
            $"Status: AKTYWNY (HTTPS / TLS)",
            $"Nasłuch Kestrel: 0.0.0.0:{Port} (wszystkie interfejsy LAN)",
            $"Adres dla telefonu: https://{HostAddress}:{Port}/api/v1",
            $"Ważność certyfikatu do: {expiry}",
            $"SHA-256 certyfikatu: {CertificateFingerprint}",
            $"Sparowane urządzenia: {deviceCount}",
            $"Zapora Windows (PowerShell Admin):",
            $"New-NetFirewallRule -DisplayName \"Homelab Control Center Mobile\" -Direction Inbound -Protocol TCP -LocalPort {Port} -Action Allow -Profile Private"
        });
    }

    private static string DevicesPath => Path.Combine(
        ConfigurationStore.DataDirectory, "mobile-devices.json");

    private static async Task<List<PairedMobileDevice>> LoadDevicesAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(DevicesPath))
            return new List<PairedMobileDevice>();
        await using var stream = File.OpenRead(DevicesPath);
        return await JsonSerializer.DeserializeAsync<List<PairedMobileDevice>>(
            stream, JsonOptions, cancellationToken) ?? new List<PairedMobileDevice>();
    }

    private async Task SaveDevicesAsync()
    {
        List<PairedMobileDevice> snapshot;
        lock (_sync)
            snapshot = _devices.ToList();

        Directory.CreateDirectory(ConfigurationStore.DataDirectory);
        string tempPath = DevicesPath + ".tmp";
        await using (var stream = File.Create(tempPath))
            await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions);
        File.Move(tempPath, DevicesPath, true);
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

public sealed class PairingRequest
{
    public string Token { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
}

public sealed class PairedMobileDevice
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public DateTimeOffset PairedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}

public sealed class MobilePairingPayload
{
    [System.Text.Json.Serialization.JsonPropertyName("v")]
    public int Version { get; set; }
    public string App { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public bool Tls { get; set; }
    public string Token { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string? ExpiresAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Json => JsonSerializer.Serialize(this, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    });
}

public sealed class ExecCommandRequest
{
    public string Command { get; set; } = string.Empty;
}

public sealed class WolCommandRequest
{
    public string? MacAddress { get; set; }
}

public sealed record MobileExecResult(
    string Stdout,
    string Stderr,
    int ExitCode);

public sealed record MobileWolResult(
    bool Sent,
    string MacAddress);

public sealed record MobileDockerSnapshot(
    bool Connected,
    IReadOnlyList<MobileServiceStatus> Containers);

public sealed record MobileHostStatus(
    string Name,
    string Address,
    string Type,
    bool Online,
    long? LatencyMs,
    string Status,
    string Id = "",
    string? MacAddress = null);

public sealed record MobileServiceStatus(
    string Id,
    string Name,
    string Type,
    string Status,
    string? Url);

public sealed record MobileEvent(
    DateTimeOffset Timestamp,
    string Level,
    string Message);
