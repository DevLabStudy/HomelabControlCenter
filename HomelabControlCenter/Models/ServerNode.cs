using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace HomelabControlCenter;

public sealed class ServerNode : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _ipAddress = string.Empty;
    private string _username = string.Empty;
    private string _type = "Server";
    private string _osDisplayName = string.Empty;
    private string _macAddress = string.Empty;
    private bool _rememberPassword;
    private bool _isOnline;
    private long? _latencyMs;
    private Brush _statusColor = Brushes.Gray;
    private string _statusText = "Nieznany";

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public string IpAddress
    {
        get => _ipAddress;
        set => SetField(ref _ipAddress, value);
    }

    public string Username
    {
        get => _username;
        set => SetField(ref _username, value);
    }

    public string Type
    {
        get => _type;
        set
        {
            if (SetField(ref _type, value))
                OnPropertyChanged(nameof(OsBadge));
        }
    }

    public string OsDisplayName
    {
        get => _osDisplayName;
        set
        {
            if (SetField(ref _osDisplayName, value))
                OnPropertyChanged(nameof(OsBadge));
        }
    }

    public string Password { get; set; } = string.Empty;
    public string MacAddress
    {
        get => _macAddress;
        set
        {
            if (SetField(ref _macAddress, value))
                OnPropertyChanged(nameof(HasMacAddress));
        }
    }

    public bool HasMacAddress => !string.IsNullOrWhiteSpace(MacAddress);

    public string OsBadge
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(OsDisplayName))
                return OsDisplayName;

            string combined = $"{Type} {Name}".ToLowerInvariant();
            if (combined.Contains("router") || combined.Contains("mikrotik") || combined.Contains("gateway")) return "ROUTER";
            if (combined.Contains("proxmox") || combined.Contains("pve")) return "PROXMOX";
            if (combined.Contains("debian")) return "DEBIAN";
            if (combined.Contains("ubuntu")) return "UBUNTU";
            if (combined.Contains("windows") || combined.Contains("win")) return "WINDOWS";
            if (combined.Contains("linux") || combined.Contains("nas") || combined.Contains("server")) return "LINUX";
            return "HOST";
        }
    }

    public bool RememberPassword
    {
        get => _rememberPassword;
        set
        {
            if (SetField(ref _rememberPassword, value))
                OnPropertyChanged(nameof(HasSavedPasswordText));
        }
    }

    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (SetField(ref _isOnline, value))
                OnPropertyChanged(nameof(LatencyText));
        }
    }

    public long? LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (SetField(ref _latencyMs, value))
                OnPropertyChanged(nameof(LatencyText));
        }
    }

    public Brush StatusColor
    {
        get => _statusColor;
        set => SetField(ref _statusColor, value);
    }

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public string LatencyText =>
        !IsOnline || !LatencyMs.HasValue || LatencyMs.Value < 0
            ? "—"
            : LatencyMs.Value == 0 ? "<1 ms" : $"{LatencyMs.Value} ms";
    public string HasSavedPasswordText => RememberPassword ? "w pamięci" : "nie";

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
