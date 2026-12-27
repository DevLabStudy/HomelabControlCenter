using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace HomelabControlCenter.Services;

public enum HostKeyVerdict { NewHostTrusted, Match, Mismatch }

/// <summary>
/// Trust-On-First-Use dla kluczy hosta SSH. Odcisk (SHA-256) zapisywany jest lokalnie
/// przy pierwszym połączeniu i porównywany przy kolejnych.
/// </summary>
public sealed class KnownHostsStore
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;

    public KnownHostsStore(string? path = null)
    {
        _path = path ?? Path.Combine(ConfigurationStore.DataDirectory, "known_hosts.json");
    }

    public static string Fingerprint(byte[] hostKey) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(hostKey)).TrimEnd('=');

    public HostKeyVerdict Verify(string host, int port, string algorithm, byte[] hostKey, out string fingerprint, out string? knownFingerprint)
    {
        fingerprint = Fingerprint(hostKey);
        string id = $"{host.ToLowerInvariant()}:{port}:{algorithm}";
        lock (Sync)
        {
            var hosts = Load();
            if (hosts.TryGetValue(id, out var stored))
            {
                knownFingerprint = stored;
                return string.Equals(stored, fingerprint, StringComparison.Ordinal)
                    ? HostKeyVerdict.Match
                    : HostKeyVerdict.Mismatch;
            }

            knownFingerprint = null;
            hosts[id] = fingerprint;
            Save(hosts);
            return HostKeyVerdict.NewHostTrusted;
        }
    }

    /// <summary>Podpina weryfikację TOFU pod klienta SSH. Wynik trafia do <paramref name="onVerdict"/>.</summary>
    public void Attach(BaseClient client, string host, int port, Action<HostKeyVerdict, string, string?> onVerdict)
    {
        client.HostKeyReceived += (_, e) =>
        {
            var verdict = Verify(host, port, e.HostKeyName, e.HostKey, out var fp, out var known);
            e.CanTrust = verdict != HostKeyVerdict.Mismatch;
            onVerdict(verdict, fp, known);
        };
    }

    private Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path))
                       ?? new Dictionary<string, string>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Uszkodzony plik – nie zaufamy po cichu; traktujemy jak pusty (nowe hosty zostaną ponownie zapamiętane).
        }
        return new Dictionary<string, string>();
    }

    private void Save(Dictionary<string, string> hosts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(hosts, JsonOptions));
        File.Move(tmp, _path, true);
    }
}
