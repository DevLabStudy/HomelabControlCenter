using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomelabControlCenter.Services;

public static partial class MacAddressService
{
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(5);

    [GeneratedRegex(@"^(?:[0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(?:-[0-9A-Fa-f]{2}){5})$")]
    private static partial Regex StrictMacRegex();

    [GeneratedRegex(@"([0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(?:-[0-9A-Fa-f]{2}){5})")]
    private static partial Regex ArpMacTokenRegex();

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && StrictMacRegex().IsMatch(value.Trim());

    public static bool IsValidOrEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsValid(value);

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        string trimmed = value.Trim();
        if (!StrictMacRegex().IsMatch(trimmed))
            return string.Empty;

        return trimmed.Replace('-', ':').ToUpperInvariant();
    }

    public static async Task<string?> TryLookupMacFromArpAsync(
        string? ipOrHost,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ipOrHost))
            return null;

        string targetIp = ipOrHost.Trim();
        if (!IPAddress.TryParse(targetIp, out _))
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(targetIp, cancellationToken);
                var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                if (ipv4 == null)
                    return null;
                targetIp = ipv4.ToString();
            }
            catch
            {
                return null;
            }
        }

        string fileName = OperatingSystem.IsWindows() ? "arp" : "ip";
        string[] args = OperatingSystem.IsWindows()
            ? ["-a"]
            : ["neigh", "show"];

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LookupTimeout);

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process == null)
                return null;

            string output = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (!ContainsExactIp(line, targetIp))
                    continue;

                var match = ArpMacTokenRegex().Match(line);
                if (match.Success)
                {
                    string normalized = Normalize(match.Value);
                    if (!string.IsNullOrEmpty(normalized) && normalized != "FF:FF:FF:FF:FF:FF")
                        return normalized;
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static bool ContainsExactIp(string line, string targetIp)
    {
        var tokens = line.Split([' ', '\t', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => string.Equals(t, targetIp, StringComparison.OrdinalIgnoreCase));
    }
}
