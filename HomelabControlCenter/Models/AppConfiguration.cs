using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace HomelabControlCenter;

public sealed class AppConfiguration
{
    public int Version { get; set; } = 1;
    public List<ServerConfiguration> Hosts { get; set; } = new();
    public OrbitConfiguration Orbit { get; set; } = new();
    public MonitoringConfiguration Monitoring { get; set; } = new();
    public DesktopConfiguration Desktop { get; set; } = new();
    public MobileConfiguration Mobile { get; set; } = new();
    public SshConfiguration Ssh { get; set; } = new();
    public UpdateConfiguration Updates { get; set; } = new();
}

public sealed class ServerConfiguration
{
    public string Name { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Type { get; set; } = "Server";
    public string OsDisplayName { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
}

public sealed class OrbitConfiguration
{
    public string ApiUrl { get; set; } = "http://localhost:5001";
    public string TrustedCertificatePath { get; set; } = string.Empty;
}

public sealed class MonitoringConfiguration
{
    public bool AutoRefreshEnabled { get; set; } = true;
    public int RefreshIntervalSeconds { get; set; } = 30;
}

public sealed class DesktopConfiguration
{
    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public string Theme { get; set; } = "Dark";
}

public sealed class MobileConfiguration
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 8443;
}

public sealed class SshConfiguration
{
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class UpdateConfiguration
{
    public bool CheckOnStartup { get; set; } = true;
    public bool IncludePrereleases { get; set; }
}

public sealed class PortableConfiguration
{
    public int Version { get; set; } = 1;
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ServerConfiguration> Hosts { get; set; } = new();
    public OrbitConfiguration Orbit { get; set; } = new();
    public MonitoringConfiguration Monitoring { get; set; } = new();
    public SshConfiguration Ssh { get; set; } = new();
    public UpdateConfiguration Updates { get; set; } = new();

    [JsonIgnore]
    public string SecurityNotice => "Plik nie zawiera haseł, tokenów API ani kluczy prywatnych.";
}
