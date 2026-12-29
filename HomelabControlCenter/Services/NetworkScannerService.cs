using System;
using System.Collections.Concurrent;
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

public sealed record NetworkScanProgress(
    string SubnetLabel,
    int Scanned,
    int Total,
    int Found);

public sealed record LanAdapterInfo(
    string Name,
    string Description,
    string LocalIp,
    string SubnetPrefix,
    string GatewayIp,
    bool HasGateway,
    bool IsVirtual,
    int Priority);

public static partial class NetworkScannerService
{
    private static readonly int[] ProbePorts = [22, 80, 443, 445, 3389, 8006, 8080];
    private static readonly string[] VirtualMarkers =
    [
        "vEthernet", "Hyper-V", "WSL", "Docker", "VMware", "VirtualBox",
        "TAP-Windows", "Tailscale", "ZeroTier", "WireGuard", "Hamachi", "Loopback"
    ];

    [GeneratedRegex(@"\b((?:\d{1,3}\.){3}\d{1,3})\b")]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"([0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(?:-[0-9A-Fa-f]{2}){5})")]
    private static partial Regex MacTokenRegex();

    public static bool IsVirtualOrTunnelAdapter(NetworkInterface adapter)
    {
        if (adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback)
            return true;

        string combined = $"{adapter.Name} {adapter.Description}";
        return VirtualMarkers.Any(marker => combined.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static LanAdapterInfo? SelectPrimaryLanAdapter()
    {
        var candidates = new List<LanAdapterInfo>();

        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            IPInterfaceProperties props = adapter.GetIPProperties();
            var gateway = props.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a =>
                    a.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(a) &&
                    !IPAddress.IsLoopback(a));

            bool hasGateway = gateway != null;
            bool isVirtual = IsVirtualOrTunnelAdapter(adapter);
            int priority = (isVirtual ? 100 : 0)
                           + (hasGateway ? 0 : 20)
                           + (adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 ? 0 : 5);

            foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
            {
                IPAddress ip = ua.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                    continue;

                byte[] b = ip.GetAddressBytes();
                // Skip APIPA (169.254.x.x) and non-private addresses when selecting LAN.
                if (b[0] == 169 && b[1] == 254)
                    continue;
                if (!IsPrivateIpv4(ip.ToString()))
                    continue;

                string prefix = $"{b[0]}.{b[1]}.{b[2]}";
                candidates.Add(new LanAdapterInfo(
                    adapter.Name,
                    adapter.Description,
                    ip.ToString(),
                    prefix,
                    gateway?.ToString() ?? string.Empty,
                    hasGateway,
                    isVirtual,
                    priority));
            }
        }

        return candidates
            .OrderBy(c => c.Priority)
            .ThenBy(c => c.LocalIp.StartsWith("10.0.0.", StringComparison.Ordinal) ? 0 : 1)
            .FirstOrDefault();
    }

    public static async Task<List<DiscoveredHost>> ScanLocalArpHostsAsync(
        ISet<string> knownIps,
        IProgress<NetworkScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var adapter = SelectPrimaryLanAdapter();
        string subnetLabel = adapter != null ? $"{adapter.SubnetPrefix}.1–254" : "LAN";

        var liveIps = new ConcurrentDictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        if (adapter != null)
        {
            const int totalHosts = 254;
            int scanned = 0;
            using var throttle = new SemaphoreSlim(32);

            progress?.Report(new NetworkScanProgress(subnetLabel, 0, totalHosts, 0));

            var sweepTasks = Enumerable.Range(1, totalHosts).Select(async host =>
            {
                string targetIp = $"{adapter.SubnetPrefix}.{host}";
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    bool pingOk = false;
                    var parsedTarget = IPAddress.Parse(targetIp);

                    try
                    {
                        using var ping = new Ping();
                        var reply = await ping.SendPingAsync(parsedTarget, 700);
                        pingOk = reply.Status == IPStatus.Success &&
                                 reply.RoundtripTime >= 0 &&
                                 reply.Address != null &&
                                 reply.Address.Equals(parsedTarget);
                    }
                    catch
                    {
                        // ICMP blocked or unreachable.
                    }

                    // Always probe common TCP ports in parallel so hosts with ICMP disabled are found too.
                    var openPorts = await ProbeOpenPortsParallelAsync(targetIp, 450, cancellationToken);
                    if (pingOk || openPorts.Count > 0)
                        liveIps[targetIp] = openPorts;
                }
                catch
                {
                    // Ignore single host failure.
                }
                finally
                {
                    int current = Interlocked.Increment(ref scanned);
                    progress?.Report(new NetworkScanProgress(subnetLabel, current, totalHosts, liveIps.Count));
                    throttle.Release();
                }
            });

            await Task.WhenAll(sweepTasks);
        }

        // Read OS ARP table AFTER active sweep so MAC addresses are populated for all alive hosts.
        var arpEntries = await ReadArpEntriesAsync(cancellationToken);

        var allCandidateIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string ip in liveIps.Keys)
            allCandidateIps.Add(ip);
        foreach (string ip in arpEntries.Keys)
            allCandidateIps.Add(ip);

        var filteredIps = allCandidateIps
            .Where(ip => !knownIps.Contains(ip))
            .Where(IsPrivateIpv4)
            .ToList();

        var results = new List<DiscoveredHost>();
        using var resolveThrottle = new SemaphoreSlim(12);
        var resolveTasks = filteredIps.Select(async ip =>
        {
            await resolveThrottle.WaitAsync(cancellationToken);
            try
            {
                string mac = arpEntries.TryGetValue(ip, out var foundMac) ? foundMac : string.Empty;
                var openPorts = liveIps.TryGetValue(ip, out var ports)
                    ? ports
                    : await ProbeOpenPortsParallelAsync(ip, 400, cancellationToken);

                if (openPorts.Count == 0 && string.IsNullOrEmpty(mac))
                    return null;

                string hostname = await TryResolveHostnameAsync(ip, cancellationToken);
                string detectedOs = GuessOsFromPorts(openPorts, hostname);
                string portsText = openPorts.Count > 0 ? string.Join(", ", openPorts.OrderBy(p => p)) : "ARP/ICMP";
                return new DiscoveredHost(ip, hostname, mac, detectedOs, portsText);
            }
            catch
            {
                return null;
            }
            finally
            {
                resolveThrottle.Release();
            }
        });

        foreach (var item in await Task.WhenAll(resolveTasks))
        {
            if (item != null)
                results.Add(item);
        }

        return results
            .OrderBy(h => IpSortKey(h.IpAddress))
            .ToList();
    }

    private static uint IpSortKey(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
            return uint.MaxValue;
        byte[] b = addr.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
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
                if (string.IsNullOrEmpty(mac) || mac == "FF:FF:FF:FF:FF:FF" || mac == "00:00:00:00:00:00")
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

    private static async Task<List<int>> ProbeOpenPortsParallelAsync(
        string ip,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var open = new ConcurrentBag<int>();
        var portTasks = ProbePorts.Select(async port =>
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            try
            {
                await tcp.ConnectAsync(ip, port, cts.Token);
                if (tcp.Connected)
                    open.Add(port);
            }
            catch
            {
                // Port closed or filtered.
            }
        });

        await Task.WhenAll(portTasks);
        return open.OrderBy(p => p).ToList();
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
        if (lower.Contains("win") || openPorts.Contains(3389) || openPorts.Contains(445))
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
