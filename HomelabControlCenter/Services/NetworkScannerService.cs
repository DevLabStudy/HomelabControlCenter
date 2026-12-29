using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomelabControlCenter.Services;

public sealed record DiscoveredHost(
    string IpAddress,
    string Hostname,
    string MacAddress,
    string DetectedOs,
    string OpenPortsSummary);

public static partial class NetworkScannerService
{
    private static readonly int[] ProbePorts = [22, 8006, 80, 443, 3389];

    [GeneratedRegex(@"\b((?:\d{1,3}\.){3}\d{1,3})\b")]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"([0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(?:-[0-9A-Fa-f]{2}){5})")]
    private static partial Regex MacTokenRegex();

    public static async Task<List<DiscoveredHost>> ScanLocalArpHostsAsync(
        ISet<string> knownIps,
        CancellationToken cancellationToken = default)
    {
        // Active parallel /24 ICMP sweep so the OS ARP table contains all live hosts, not just the router.
        await SweepLocalSubnetsAsync(cancellationToken);

        var arpEntries = await ReadArpEntriesAsync(cancellationToken);
        var candidates = arpEntries
            .Where(kv => !knownIps.Contains(kv.Key))
            .Where(kv => IsPrivateIpv4(kv.Key))
            .ToList();

        var results = new List<DiscoveredHost>();
        using var throttle = new SemaphoreSlim(8);
        var tasks = candidates.Select(async entry =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                var openPorts = await ProbeOpenPortsAsync(entry.Key, cancellationToken);
                if (openPorts.Count == 0 && string.IsNullOrEmpty(entry.Value))
                    return null;

                string hostname = await TryResolveHostnameAsync(entry.Key, cancellationToken);
                string detectedOs = GuessOsFromPorts(openPorts, hostname);
                string portsText = openPorts.Count > 0 ? string.Join(", ", openPorts) : "ARP";
                return new DiscoveredHost(entry.Key, hostname, entry.Value, detectedOs, portsText);
            }
            catch
            {
                return null;
            }
            finally
            {
                throttle.Release();
            }
        });

        foreach (var item in await Task.WhenAll(tasks))
        {
            if (item != null)
                results.Add(item);
        }

        return results.OrderBy(h => h.IpAddress, StringComparer.Ordinal).ToList();
    }

    private static async Task SweepLocalSubnetsAsync(CancellationToken cancellationToken)
    {
        var prefixes = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                         ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
            .Select(ua => ua.Address)
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateIpv4(ip.ToString()))
            .Select(ip =>
            {
                var bytes = ip.GetAddressBytes();
                return $"{bytes[0]}.{bytes[1]}.{bytes[2]}";
            })
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();

        if (prefixes.Count == 0)
            return;

        using var throttle = new SemaphoreSlim(32);
        var tasks = new List<Task>();
        foreach (string prefix in prefixes)
        {
            for (int host = 1; host <= 254; host++)
            {
                string targetIp = $"{prefix}.{host}";
                tasks.Add(Task.Run(async () =>
                {
                    await throttle.WaitAsync(cancellationToken);
                    try
                    {
                        using var ping = new Ping();
                        await ping.SendPingAsync(targetIp, 300);
                    }
                    catch
                    {
                        // Host unreachable or ICMP blocked.
                    }
                    finally
                    {
                        throttle.Release();
                    }
                }, cancellationToken));
            }
        }

        await Task.WhenAll(tasks);
    }

    private static async Task<Dictionary<string, string>> ReadArpEntriesAsync(CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string fileName = OperatingSystem.IsWindows() ? "arp" : "ip";
        string[] args = OperatingSystem.IsWindows() ? ["-a"] : ["neigh", "show"];

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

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
                return entries;

            string output = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var ipMatch = Ipv4Regex().Match(rawLine);
                var macMatch = MacTokenRegex().Match(rawLine);
                if (!ipMatch.Success || !macMatch.Success)
                    continue;

                string ip = ipMatch.Groups[1].Value;
                string mac = MacAddressService.Normalize(macMatch.Value);
                if (string.IsNullOrEmpty(mac) || mac == "FF:FF:FF:FF:FF:FF")
                    continue;

                entries[ip] = mac;
            }
        }
        catch
        {
            // Return whatever was collected.
        }

        return entries;
    }

    private static async Task<List<int>> ProbeOpenPortsAsync(string ip, CancellationToken cancellationToken)
    {
        var open = new List<int>();
        foreach (int port in ProbePorts)
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(350));
            try
            {
                await tcp.ConnectAsync(ip, port, cts.Token);
                open.Add(port);
            }
            catch
            {
                // Port closed or filtered.
            }
        }
        return open;
    }

    private static async Task<string> TryResolveHostnameAsync(string ip, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(600));
            var entry = await Dns.GetHostEntryAsync(ip, cts.Token);
            return string.IsNullOrWhiteSpace(entry.HostName) ? ip : entry.HostName;
        }
        catch
        {
            return ip;
        }
    }

    private static string GuessOsFromPorts(List<int> openPorts, string hostname)
    {
        string lower = hostname.ToLowerInvariant();
        if (openPorts.Contains(8006) || lower.Contains("proxmox") || lower.Contains("pve"))
            return "Proxmox VE";
        if (lower.Contains("debian"))
            return "Debian";
        if (lower.Contains("ubuntu"))
            return "Ubuntu";
        if (lower.Contains("win"))
            return "Windows";
        if (openPorts.Contains(22))
            return "Linux";
        return "Server";
    }

    private static bool IsPrivateIpv4(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = addr.GetAddressBytes();
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168);
    }
}
