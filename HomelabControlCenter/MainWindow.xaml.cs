using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using QRCoder;
using HomelabControlCenter.Services;

// Jawne aliasy eliminujące konflikt między WPF a WPF-UI oraz System
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;
using Renci.SshNet;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBox = System.Windows.MessageBox;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace HomelabControlCenter
{
    public partial class MainWindow : FluentWindow
    {
        public ObservableCollection<ServerNode> Servers { get; }
        public ObservableCollection<OrbitContainer> OrbitContainers { get; } = new ObservableCollection<OrbitContainer>();
        public ObservableCollection<PairedMobileDevice> PairedDevices { get; } = new();
        private ServerNode? _selectedServer;
        private SshClient? _sshClient;
        private readonly OrbitApiClient _orbitApi = new OrbitApiClient();
        private readonly ConfigurationStore _configurationStore = new();
        private readonly EventLogService _eventLog = new();
        private readonly WindowsIntegrationService _windowsIntegration = new();
        private readonly GitHubUpdateService _updateService = new();
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private readonly DispatcherTimer _refreshTimer = new();
        private MobileApiService _mobileApi = null!;
        private AppConfiguration _configuration = new();
        private ICollectionView? _serversView;
        private ICollectionView? _servicesView;
        private DateTime _nextRefreshAt;
        private bool _isRefreshing;
        private bool _exitRequested;
        private string _currentPairingJson = string.Empty;
        private readonly List<string> _commandHistory = new();
        private int _historyIndex = -1;
        private CancellationTokenSource? _activeCommandCts;
        private SshCommand? _activeSshCommand;
        private static readonly HashSet<string> InteractiveFullScreenCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "nano", "vi", "vim", "nvim", "htop", "top", "less", "more", "man", "mc", "tmux", "screen", "btop"
        };
        private static readonly Regex AnsiEscapeRegex = new(
            @"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[@-Z\\-_]",
            RegexOptions.Compiled);

        public MainWindow()
        {
            InitializeComponent();
            ApplyPalette(false);

            Servers = new ObservableCollection<ServerNode>();
            _serversView = CollectionViewSource.GetDefaultView(Servers);
            _serversView.Filter = FilterServer;
            ServerItemsControl.ItemsSource = _serversView;
            _servicesView = CollectionViewSource.GetDefaultView(OrbitContainers);
            _servicesView.Filter = FilterService;
            OrbitContainersControl.ItemsSource = _servicesView;
            PairedDevicesControl.ItemsSource = PairedDevices;
            EventLogControl.ItemsSource = _eventLog.Entries;

            _mobileApi = new MobileApiService(
                GetMobileHosts,
                GetMobileServices,
                GetMobileEvents,
                ExecMobileHostCommandAsync,
                WakeMobileHostAsync,
                GetMobileDockerSnapshotAsync,
                ExecuteMobileDockerActionAsync);
            _mobileApi.DevicesChanged += OnPairedDevicesChanged;
            _refreshTimer.Interval = TimeSpan.FromSeconds(1);
            _refreshTimer.Tick += RefreshTimer_Tick;
            Closing += MainWindow_Closing;
            Closed += MainWindow_Closed;
            string versionText =
                $"{GitHubUpdateService.CurrentVersion.Major}.{GitHubUpdateService.CurrentVersion.Minor}.{GitHubUpdateService.CurrentVersion.Build}";
            TxtPoweredByOrbit.Text = $"Powered by Orbit • v{versionText}";
            if (TxtContactAppVersion != null)
                TxtContactAppVersion.Text = $"v{versionText}";
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _windowsIntegration.InitializeTray(ShowFromTray, ExitApplication);
            await LoadApplicationSettingsAsync();

            if (TryDetectLocalNetwork(out string network, out int prefixLength, out string localAddress))
            {
                TxtScanSubnet.Text = network + "/" + prefixLength;
                TxtDetectedNetwork.Text = "Aktywna sieć: " + network + "/" + prefixLength + " • IP: " + localAddress;
            }
            else
            {
                TxtDetectedNetwork.Text = "Nie wykryto aktywnej sieci IPv4";
            }

            LogEvent("INFO", "Aplikacja uruchomiona.");
            StartRefreshTimer();
            await RefreshStatusesAsync();
            if (_configuration.Mobile.Enabled)
            {
                try
                {
                    await StartMobileApiAsync();
                }
                catch (Exception ex)
                {
                    LogEvent("ERROR", $"Automatyczny start serwera mobilnego: {ex.Message}");
                    ShowToast("Serwer mobilny nie został uruchomiony", ex.Message, true);
                }
            }

            if (_configuration.Updates.CheckOnStartup)
                await CheckForUpdatesAsync(showNoUpdate: false);
        }

        private string ShowDevLabInput(string title, string prompt, string defaultValue = "")
        {
            var dialog = new CustomInputDialog(title, prompt, defaultValue);
            dialog.Owner = this;
            if (dialog.ShowDialog() == true)
            {
                return dialog.ResponseText;
            }
            return string.Empty;
        }

        private void LogEvent(string level, string message)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _eventLog.Add(level, message);
                if (_mobileApi?.IsRunning == true)
                {
                    _ = _mobileApi.BroadcastEventAsync(new MobileEvent(
                        DateTimeOffset.Now, level, message));
                }
            });
        }

        private void ShowToast(string title, string message, bool isError = false)
        {
            if (ToastHost == null)
                return;

            double workWidth = SystemParameters.WorkArea.Width;
            double workHeight = SystemParameters.WorkArea.Height;
            double windowWidth = ActualWidth > 0 ? Math.Max(260, ActualWidth - 300) : workWidth;
            double maxToastWidth = Math.Max(220, Math.Min(380, Math.Min(windowWidth - 40, workWidth - 48)));
            double maxToastHeight = Math.Max(140, workHeight * 0.35);

            var accent = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(isError ? "#EF4444" : "#3898B8"));
            var toast = new Border
            {
                MinWidth = 240,
                MaxWidth = maxToastWidth,
                MaxHeight = maxToastHeight,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#111318")),
                BorderBrush = accent,
                BorderThickness = new Thickness(1),
                RenderTransform = new TranslateTransform(32, 0),
                Child = new StackPanel
                {
                    Children =
                    {
                        new WpfTextBlock
                        {
                            Text = title,
                            Foreground = Brushes.White,
                            FontSize = 14,
                            FontWeight = FontWeights.Bold,
                            TextWrapping = TextWrapping.Wrap
                        },
                        new WpfTextBlock
                        {
                            Text = message,
                            Foreground = new SolidColorBrush(
                                (Color)ColorConverter.ConvertFromString("#94A3B8")),
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Margin = new Thickness(0, 4, 0, 0)
                        }
                    }
                }
            };
            ToastHost.Children.Add(toast);
            toast.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1,
                TimeSpan.FromMilliseconds(180)));
            ((TranslateTransform)toast.RenderTransform).BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(32, 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180));
                fade.Completed += (_, _) => ToastHost.Children.Remove(toast);
                toast.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            timer.Start();
        }

        private bool FilterServer(object value)
        {
            if (value is not ServerNode server)
                return false;
            string query = TxtHostSearch?.Text.Trim() ?? string.Empty;
            bool matchesText = string.IsNullOrWhiteSpace(query) ||
                server.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                server.IpAddress.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                server.Type.Contains(query, StringComparison.OrdinalIgnoreCase);

            string? selectedStatus = (CmbHostStatus?.SelectedItem as WpfComboBoxItem)?
                .Content?.ToString();
            bool matchesStatus = string.IsNullOrWhiteSpace(selectedStatus) ||
                selectedStatus == "Wszystkie" ||
                (selectedStatus == "Online" && server.IsOnline) ||
                (selectedStatus == "Offline" && !server.IsOnline);
            return matchesText && matchesStatus;
        }

        private bool FilterService(object value)
        {
            if (value is not OrbitContainer container)
                return false;
            string query = TxtServiceSearch?.Text.Trim() ?? string.Empty;
            bool matchesText = string.IsNullOrWhiteSpace(query) ||
                container.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                container.Image.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (container.PortsSummary?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

            string? selectedStatus = (CmbServiceStatus?.SelectedItem as WpfComboBoxItem)?
                .Content?.ToString();
            bool matchesStatus = string.IsNullOrWhiteSpace(selectedStatus) ||
                selectedStatus == "Wszystkie" ||
                (selectedStatus == "Online" &&
                    container.Status.Contains("up", StringComparison.OrdinalIgnoreCase)) ||
                (selectedStatus == "Offline" &&
                    !container.Status.Contains("up", StringComparison.OrdinalIgnoreCase));
            return matchesText && matchesStatus;
        }

        private static async Task<IPAddress?> ResolveTargetIpAsync(string hostOrIp)
        {
            if (IPAddress.TryParse(hostOrIp, out var parsed))
                return parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(hostOrIp);
                var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                var chosen = ipv4 ?? addresses.FirstOrDefault();
                return chosen?.IsIPv4MappedToIPv6 == true ? chosen.MapToIPv4() : chosen;
            }
            catch
            {
                return null;
            }
        }

        private async Task RefreshStatusesAsync()
        {
            if (!await _refreshLock.WaitAsync(0))
                return;
            try
            {
                _isRefreshing = true;
                RefreshProgress.IsIndeterminate = true;
                RefreshProgress.Visibility = Visibility.Visible;
                TxtRefreshStatus.Text = "Odświeżanie...";
                var failures = new List<string>();
                var hostLogs = new List<(string Level, string Message)>();
                var onlineBrush = (Brush)FindResource("StatusOnline");
                var offlineBrush = (Brush)FindResource("StatusOffline");
                var checkingBrush = (Brush)FindResource("TextMuted");

                await Task.WhenAll(Servers.Select(async server =>
                {
                    bool finished = false;
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.IsOnline = false;
                            server.LatencyMs = null;
                            server.StatusColor = checkingBrush;
                            server.StatusText = "Sprawdzanie...";
                        });

                        bool online = false;
                        long? latencyMs = null;
                        var details = new List<string>();

                        string host = server.IpAddress.Trim();
                        IPAddress? targetIp = await ResolveTargetIpAsync(host);

                        if (targetIp == null)
                        {
                            details.Add("ping=DnsFailed");
                        }
                        else
                        {
                            using var ping = new Ping();
                            var pingSw = Stopwatch.StartNew();
                            var reply = await ping.SendPingAsync(targetIp, 1200);
                            pingSw.Stop();
                            IPAddress? replyIp = reply.Address?.IsIPv4MappedToIPv6 == true
                                ? reply.Address.MapToIPv4()
                                : reply.Address;

                            if (reply.Status == IPStatus.Success &&
                                replyIp != null &&
                                replyIp.Equals(targetIp))
                            {
                                online = true;
                                latencyMs = reply.RoundtripTime > 0
                                    ? reply.RoundtripTime
                                    : pingSw.ElapsedMilliseconds;
                                string rttLabel = latencyMs == 0 ? "<1 ms" : $"{latencyMs}ms";
                                details.Add($"ping={rttLabel}");
                            }
                            else if (reply.Status == IPStatus.Success && replyIp != null && !replyIp.Equals(targetIp))
                            {
                                details.Add($"ping=AddressMismatch({replyIp})");
                            }
                            else
                            {
                                details.Add($"ping={reply.Status}");
                            }
                        }

                        if (!online && targetIp != null)
                        {
                            foreach (int port in new[] { 22, 8006 })
                            {
                                using var tcp = new TcpClient();
                                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                                var sw = Stopwatch.StartNew();
                                try
                                {
                                    await tcp.ConnectAsync(targetIp, port, cts.Token);
                                    sw.Stop();
                                    if (tcp.Connected)
                                    {
                                        online = true;
                                        latencyMs = sw.ElapsedMilliseconds;
                                        details.Add($"tcp{port}=open({latencyMs}ms)");
                                        break;
                                    }
                                    details.Add($"tcp{port}=closed");
                                }
                                catch
                                {
                                    details.Add($"tcp{port}=closed");
                                }
                            }
                        }

                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.IsOnline = online;
                            server.LatencyMs = online ? latencyMs : null;
                            server.StatusColor = online ? onlineBrush : offlineBrush;
                            server.StatusText = online ? "Online" : "Offline";
                        });
                        finished = true;

                        string stateText = online ? "ONLINE" : "OFFLINE";
                        lock (hostLogs)
                            hostLogs.Add((online ? "INFO" : "WARN", $"{server.Name} ({server.IpAddress}): {stateText} ({string.Join(", ", details)})"));
                    }
                    catch (Exception ex)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            server.IsOnline = false;
                            server.LatencyMs = null;
                            server.StatusColor = offlineBrush;
                            server.StatusText = "Offline";
                        });
                        finished = true;
                        lock (failures)
                            failures.Add($"{server.Name} ({server.IpAddress}): OFFLINE (error={ex.Message})");
                    }
                    finally
                    {
                        if (!finished)
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                server.IsOnline = false;
                                server.LatencyMs = null;
                                server.StatusColor = offlineBrush;
                                server.StatusText = "Offline";
                            });
                        }
                    }
                }));

                _serversView?.Refresh();
                foreach (var entry in hostLogs.OrderBy(x => x.Message, StringComparer.OrdinalIgnoreCase))
                    LogEvent(entry.Level, entry.Message);
                foreach (string failure in failures)
                    LogEvent("ERROR", $"Ping {failure}");
                TxtRefreshStatus.Text = $"Zaktualizowano {DateTime.Now:HH:mm:ss}";
                LogEvent("INFO",
                    $"Odświeżono {Servers.Count} hostów; online {Servers.Count(server => server.IsOnline)}.");
                _nextRefreshAt = DateTime.Now.AddSeconds(
                    Math.Max(10, _configuration.Monitoring.RefreshIntervalSeconds));
            }
            catch (Exception ex)
            {
                TxtRefreshStatus.Text = "Błąd odświeżania";
                LogEvent("ERROR", $"Odświeżanie statusów: {ex.Message}");
                ShowToast("Błąd odświeżania", ex.Message, true);
            }
            finally
            {
                _isRefreshing = false;
                RefreshProgress.Visibility = Visibility.Collapsed;
                _refreshLock.Release();
            }
        }

        private void StartRefreshTimer()
        {
            _refreshTimer.Stop();
            int interval = Math.Max(10, _configuration.Monitoring.RefreshIntervalSeconds);
            _nextRefreshAt = DateTime.Now.AddSeconds(interval);
            TxtRefreshCountdown.Text = _configuration.Monitoring.AutoRefreshEnabled
                ? $"za {interval} s"
                : "auto: wyłączone";
            _refreshTimer.Start();
        }

        private async void RefreshTimer_Tick(object? sender, EventArgs e)
        {
            if (_configuration.Monitoring.AutoRefreshEnabled)
            {
                TimeSpan remaining = _nextRefreshAt - DateTime.Now;
                TxtRefreshCountdown.Text = $"za {Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds))} s";
                if (remaining <= TimeSpan.Zero && !_isRefreshing)
                    await RefreshStatusesAsync();
            }
            else
            {
                TxtRefreshCountdown.Text = "auto: wyłączone";
            }
        }

        private IReadOnlyList<MobileHostStatus> GetMobileHosts() =>
            Servers.Select(server => new MobileHostStatus(
                server.Name,
                server.IpAddress,
                server.Type,
                server.IsOnline,
                server.LatencyMs,
                server.StatusText,
                server.IpAddress,
                string.IsNullOrWhiteSpace(server.MacAddress) ? null : server.MacAddress)).ToList();

        private IReadOnlyList<MobileServiceStatus> GetMobileServices() =>
            OrbitContainers.Select(container => new MobileServiceStatus(
                container.Id,
                container.Name,
                container.Image,
                container.Status,
                container.WebUrl)).ToList();

        private ServerNode FindServerByIdOrAddress(string id)
        {
            ServerNode? match = null;
            Dispatcher.Invoke(() =>
            {
                match = Servers.FirstOrDefault(s =>
                    string.Equals(s.IpAddress, id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s.Name, id, StringComparison.OrdinalIgnoreCase));
            });
            return match ?? throw new KeyNotFoundException($"Nie znaleziono hosta '{id}'.");
        }

        private async Task<MobileExecResult> ExecMobileHostCommandAsync(
            string hostId,
            string command,
            CancellationToken cancellationToken)
        {
            var server = FindServerByIdOrAddress(hostId);
            if (string.IsNullOrEmpty(server.Password))
                throw new InvalidOperationException($"Host {server.Name} nie ma zapisanego hasła SSH w aplikacji PC (zaznacz 'Zapamiętaj hasło').");

            int timeoutSeconds = Math.Clamp(_configuration.Ssh.TimeoutSeconds, 1, 300);
            return await Task.Run(() =>
            {
                using var client = new SshClient(server.IpAddress, server.Username, server.Password);
                new KnownHostsStore().Attach(client, server.IpAddress, 22, (verdict, _, _) =>
                {
                    if (verdict == HostKeyVerdict.Mismatch)
                        LogEvent("ERROR", $"Mobile SSH ({server.Name}): klucz hosta uległ zmianie!");
                });
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                client.Connect();
                try
                {
                    using var cmd = client.CreateCommand(command);
                    cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
                    string stdout = cmd.Execute();
                    string stderr = cmd.Error ?? string.Empty;
                    int exitCode = cmd.ExitStatus ?? 0;
                    LogEvent("INFO", $"Mobile SSH ({server.Name}): {command} [exit {exitCode}]");
                    return new MobileExecResult(stdout, stderr, exitCode);
                }
                finally
                {
                    if (client.IsConnected)
                        client.Disconnect();
                }
            }, cancellationToken);
        }

        private async Task<MobileWolResult> WakeMobileHostAsync(
            string hostId,
            string? macOverride,
            CancellationToken cancellationToken)
        {
            var server = FindServerByIdOrAddress(hostId);
            string formattedMac = !string.IsNullOrWhiteSpace(macOverride)
                ? MacAddressService.Normalize(macOverride)
                : MacAddressService.Normalize(server.MacAddress);
            if (string.IsNullOrEmpty(formattedMac))
                throw new InvalidOperationException($"Host {server.Name} nie ma poprawnego adresu MAC dla Wake-on-LAN.");

            string normalizedMac = formattedMac.Replace(":", "");
            byte[] macBytes = Convert.FromHexString(normalizedMac);
            byte[] magicPacket = new byte[6 + 16 * 6];
            Array.Fill(magicPacket, (byte)0xFF, 0, 6);
            for (int i = 0; i < 16; i++)
                Buffer.BlockCopy(macBytes, 0, magicPacket, 6 + i * 6, 6);

            var broadcastTargets = new HashSet<IPAddress> { IPAddress.Broadcast };
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || IsVirtualOrTunnelAdapter(adapter))
                        continue;

                    foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null)
                            continue;

                        byte[] ipBytes = unicast.Address.GetAddressBytes();
                        byte[] maskBytes = unicast.IPv4Mask.GetAddressBytes();
                        byte[] bcastBytes = new byte[4];
                        for (int i = 0; i < 4; i++)
                            bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                        broadcastTargets.Add(new IPAddress(bcastBytes));
                    }
                }
            }
            catch
            {
                // Fallback to IPAddress.Broadcast only if adapter enumeration fails.
            }

            using var udp = new UdpClient { EnableBroadcast = true };
            int sentCount = 0;
            foreach (IPAddress target in broadcastTargets)
            {
                foreach (int port in new[] { 9, 7 })
                {
                    try
                    {
                        await udp.SendAsync(magicPacket, magicPacket.Length, new IPEndPoint(target, port));
                        sentCount++;
                    }
                    catch
                    {
                        // Ignore per-interface send failures as long as at least one broadcast succeeds.
                    }
                }
            }

            if (sentCount == 0)
                throw new InvalidOperationException($"Nie udało się wysłać pakietu Wake-on-LAN do {server.Name}.");

            LogEvent("INFO", $"Wysłano Wake-on-LAN do {server.Name} ({formattedMac}) na {string.Join(", ", broadcastTargets)}.");
            return new MobileWolResult(true, formattedMac);
        }

        private async Task<MobileDockerSnapshot> GetMobileDockerSnapshotAsync(CancellationToken cancellationToken)
        {
            bool connected = false;
            await Dispatcher.InvokeAsync(() =>
            {
                connected = TxtOrbitStatus.Text.StartsWith("Połączono", StringComparison.OrdinalIgnoreCase);
            });

            if (connected)
            {
                try
                {
                    var containers = await _orbitApi.GetContainersAsync(cancellationToken);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        OrbitContainers.Clear();
                        foreach (var c in containers)
                            OrbitContainers.Add(c);
                        UpdateDockerEmptyState();
                    });
                }
                catch
                {
                    // W razie chwilowego błędu odświeżenia zwróć ostatni stan.
                }
            }

            IReadOnlyList<MobileServiceStatus> snapshot = Array.Empty<MobileServiceStatus>();
            await Dispatcher.InvokeAsync(() =>
            {
                snapshot = GetMobileServices();
            });
            return new MobileDockerSnapshot(connected, snapshot);
        }

        private async Task ExecuteMobileDockerActionAsync(
            string containerId,
            string action,
            CancellationToken cancellationToken)
        {
            bool connected = false;
            await Dispatcher.InvokeAsync(() =>
            {
                connected = TxtOrbitStatus.Text.StartsWith("Połączono", StringComparison.OrdinalIgnoreCase);
            });
            if (!connected)
                throw new InvalidOperationException("Brak połączenia z Orbit API na PC.");

            await _orbitApi.ExecuteContainerActionAsync(containerId, action, cancellationToken);
            var containers = await _orbitApi.GetContainersAsync(cancellationToken);
            await Dispatcher.InvokeAsync(() =>
            {
                OrbitContainers.Clear();
                foreach (var c in containers)
                    OrbitContainers.Add(c);
                TxtOrbitStatus.Text = $"Połączono • {OrbitContainers.Count} kont.";
                UpdateDockerEmptyState();
            });
            LogEvent("INFO", $"Mobile Orbit: {action} kontenera {containerId}.");
        }

        private IReadOnlyList<MobileEvent> GetMobileEvents() =>
            _eventLog.Entries.Take(100).Reverse().Select(entry =>
                new MobileEvent(entry.Timestamp, entry.Level, entry.Message)).ToList();

        private async Task StartMobileApiAsync()
        {
            if (!int.TryParse(TxtMobileApiPort.Text, out int port))
                port = 8443;
            if (!TryDetectLocalNetwork(out _, out _, out string localAddress))
                throw new InvalidOperationException("Nie znaleziono aktywnego adresu IPv4 w LAN.");

            await _mobileApi.StartAsync(port, localAddress);
            TxtMobileServerStatus.Text = $"AKTYWNY • Nasłuch 0.0.0.0:{port} (HTTPS / TLS)";
            TxtMobileServerStatus.Foreground = (Brush)FindResource("StatusOnline");
            TxtMobileEndpointBadge.Text = $"{localAddress}:{port}";
            SidebarApiDot.Fill = (Brush)FindResource("StatusOnline");
            SidebarApiStatus.Text = $"{localAddress}:{port}";
            TxtMobileDiagnostics.Text = _mobileApi.GetDiagnostics();
            ChkMobileApiEnabled.IsChecked = true;
            OnPairedDevicesChanged();
            GeneratePairingQr();
            LogEvent("INFO", $"Uruchomiono lokalny serwer mobilny na {localAddress}:{port}.");
        }

        private void GeneratePairingQr()
        {
            var payload = _mobileApi.GeneratePairingPayload();
            _currentPairingJson = payload.Json;
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(_currentPairingJson, QRCodeGenerator.ECCLevel.Q);
            using var qr = new PngByteQRCode(data);
            byte[] bytes = qr.GetGraphic(10);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(bytes);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            QrImage.Source = image;
            TxtQrPayloadDisplay.Text = $"https://{payload.Host}:{payload.Port} • token ważny 5 min";
            TxtQrTokenDisplay.Text = $"Token: {payload.Token}";
            TxtQrFingerprint.Text = payload.Fingerprint;
        }

        private void OnPairedDevicesChanged()
        {
            Dispatcher.BeginInvoke(() =>
            {
                PairedDevices.Clear();
                foreach (var device in _mobileApi.Devices)
                    PairedDevices.Add(device);
            });
        }

        private async void BtnStartMobileApi_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await StartMobileApiAsync();
                ShowToast("Serwer mobilny uruchomiony", TxtMobileEndpointBadge.Text);
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Serwer mobilny: {ex.Message}");
                ShowToast("Nie uruchomiono serwera mobilnego", ex.Message, true);
            }
        }

        private async void BtnStopMobileApi_Click(object sender, RoutedEventArgs e)
        {
            await _mobileApi.StopAsync();
            ChkMobileApiEnabled.IsChecked = false;
            TxtMobileServerStatus.Text = "Zatrzymany";
            TxtMobileServerStatus.Foreground = (Brush)FindResource("TextSecondary");
            TxtMobileEndpointBadge.Text = "Adres IP:port pojawi się po uruchomieniu";
            SidebarApiDot.Fill = (Brush)FindResource("TextMuted");
            SidebarApiStatus.Text = "API wył.";
            TxtMobileDiagnostics.Text = _mobileApi.GetDiagnostics();
            TxtQrTokenDisplay.Text = string.Empty;
            QrImage.Source = null;
            ShowToast("Serwer mobilny zatrzymany", "Połączenia zostały zamknięte.");
        }

        private void BtnCopyMobileEndpoint_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string endpoint = _mobileApi.IsRunning
                    ? $"{_mobileApi.HostAddress}:{_mobileApi.Port}"
                    : TxtMobileEndpointBadge.Text;
                Clipboard.SetText(endpoint);
                ShowToast("Skopiowano adres", endpoint);
            }
            catch (Exception ex)
            {
                ShowToast("Błąd kopiowania", ex.Message, true);
            }
        }

        private void BtnRefreshMobileDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            TxtMobileDiagnostics.Text = _mobileApi.GetDiagnostics();
            OnPairedDevicesChanged();
            ShowToast("Odświeżono diagnostykę", "Sprawdzono stan lokalnego HTTPS API.");
        }

        private async void BtnCheckForUpdates_Click(object sender, RoutedEventArgs e) =>
            await CheckForUpdatesAsync(showNoUpdate: true);

        private async Task CheckForUpdatesAsync(bool showNoUpdate)
        {
            try
            {
                TxtUpdateStatus.Text = "Sprawdzanie dostępności aktualizacji...";
                var result = await _updateService.CheckAsync(
                    ChkIncludePrereleases.IsChecked == true);
                if (!result.IsUpdateAvailable || result.Release == null)
                {
                    TxtUpdateStatus.Text =
                        $"Masz aktualną wersję {FormatVersion(result.CurrentVersion)}.";
                    if (showNoUpdate)
                        ShowToast("Brak nowych aktualizacji", TxtUpdateStatus.Text);
                    return;
                }

                string tag = result.Release.TagName;
                TxtUpdateStatus.Text = $"Dostępna aktualizacja {tag}.";
                var choice = MessageBox.Show(
                    $"Dostępna jest wersja {tag}.\n\nPobrać, zweryfikować i zainstalować ją teraz?",
                    "Aktualizacja Homelab Control Center",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (choice != MessageBoxResult.Yes)
                    return;

                TxtUpdateStatus.Text = $"Pobieranie i weryfikowanie {tag}...";
                string installerPath = await _updateService.DownloadAndVerifyAsync(result.Release);
                GitHubUpdateService.StartElevatedInstaller(installerPath);

                _exitRequested = true;
                if (_sshClient?.IsConnected == true)
                    _sshClient.Disconnect();
                await _mobileApi.StopAsync();
                Close();
            }
            catch (Exception ex)
            {
                TxtUpdateStatus.Text = $"Sprawdzanie aktualizacji nie powiodło się: {ex.Message}";
                LogEvent("ERROR", $"Aktualizacja: {ex.Message}");
                ShowToast("Nie sprawdzono aktualizacji", ex.Message, true);
            }
        }

        private static string FormatVersion(Version version) =>
            $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";

        private async void BtnRevokeDevice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: string deviceId })
                return;
            await _mobileApi.RevokeDeviceAsync(deviceId);
            LogEvent("WARN", $"Unieważniono urządzenie mobilne {deviceId}.");
            ShowToast("Unieważniono urządzenie", "Token dostępu przestanie działać.");
        }

        private async void BtnRefreshStatuses_Click(object sender, RoutedEventArgs e) =>
            await RefreshStatusesAsync();

        private void TxtHostSearch_TextChanged(object sender, TextChangedEventArgs e) =>
            _serversView?.Refresh();

        private void CmbHostStatus_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            _serversView?.Refresh();

        private void TxtServiceSearch_TextChanged(object sender, TextChangedEventArgs e) =>
            _servicesView?.Refresh();

        private void CmbServiceStatus_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            _servicesView?.Refresh();

        private async void BtnExportConfiguration_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = "Eksport konfiguracji Homelab Control Center",
                Filter = "Konfiguracja JSON (*.json)|*.json",
                FileName = $"homelab-control-center-{DateTime.Now:yyyyMMdd}.json"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                await SaveCurrentConfigurationAsync(persistImmediately: false);
                await _configurationStore.ExportAsync(dialog.FileName, new PortableConfiguration
                {
                    Hosts = _configuration.Hosts,
                    Orbit = _configuration.Orbit,
                    Monitoring = _configuration.Monitoring
                });
                LogEvent("INFO", $"Wyeksportowano konfigurację do {dialog.FileName}.");
                ShowToast(
                    "Wyeksportowano konfigurację",
                    "Plik nie zawiera haseł, tokenów API ani kluczy prywatnych.");
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Eksport konfiguracji: {ex.Message}");
                ShowToast("Nie wyeksportowano konfiguracji", ex.Message, true);
            }
        }

        private async void BtnImportConfiguration_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Import konfiguracji Homelab Control Center",
                Filter = "Konfiguracja JSON (*.json)|*.json",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                var imported = await _configurationStore.ImportAsync(dialog.FileName);
                Servers.Clear();
                foreach (var server in imported.Hosts)
                {
                    Servers.Add(new ServerNode
                    {
                        Name = server.Name,
                        IpAddress = server.IpAddress,
                        Username = server.Username,
                        Type = server.Type,
                        OsDisplayName = server.OsDisplayName,
                        MacAddress = server.MacAddress
                    });
                }
                TxtOrbitApiUrl.Text = imported.Orbit.ApiUrl;
                TxtOrbitCertificatePath.Text = imported.Orbit.TrustedCertificatePath;
                ChkAutoRefresh.IsChecked = imported.Monitoring.AutoRefreshEnabled;
                TxtRefreshInterval.Text = imported.Monitoring.RefreshIntervalSeconds.ToString();
                await SaveCurrentConfigurationAsync();
                StartRefreshTimer();
                _ = RefreshStatusesAsync();
                LogEvent("INFO", $"Zaimportowano {imported.Hosts.Count} hostów.");
                ShowToast("Zaimportowano konfigurację", $"Wczytano {imported.Hosts.Count} hostów.");
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Import konfiguracji: {ex.Message}");
                ShowToast("Nie zaimportowano konfiguracji", ex.Message, true);
            }
        }

        private void BtnCopyEventLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_eventLog.CopyText());
                ShowToast("Skopiowano log zdarzeń", $"Skopiowano {_eventLog.Entries.Count} wpisów.");
            }
            catch (Exception ex)
            {
                ShowToast("Nie skopiowano logu", ex.Message, true);
            }
        }

        private void BtnClearEventLog_Click(object sender, RoutedEventArgs e)
        {
            _eventLog.Entries.Clear();
            LogEvent("INFO", "Wyczyszczono lokalny log zdarzeń.");
        }

        private void ShowFromTray()
        {
            Dispatcher.BeginInvoke(() =>
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
            });
        }

        private void ExitApplication()
        {
            _exitRequested = true;
            Dispatcher.BeginInvoke(Close);
        }

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_exitRequested || ChkMinimizeToTray.IsChecked != true)
                return;
            e.Cancel = true;
            Hide();
            _windowsIntegration.ShowNotification(
                "Homelab Control Center",
                "Aplikacja nadal działa w zasobniku systemowym.");
        }

        private async void MainWindow_Closed(object? sender, EventArgs e)
        {
            _refreshTimer.Stop();
            await _mobileApi.DisposeAsync();
            _orbitApi.Dispose();
            _updateService.Dispose();
            _windowsIntegration.Dispose();
        }

        private void CmbAppTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbAppTheme == null || CmbAppTheme.SelectedItem is not WpfComboBoxItem selectedItem) return;
            string? content = selectedItem.Content?.ToString();
            if (content != null)
                ApplyPalette(content.Contains("Jasny", StringComparison.OrdinalIgnoreCase));
        }

        private void BtnToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            int next = CmbAppTheme.SelectedIndex == 1 ? 0 : 1;
            CmbAppTheme.SelectedIndex = next;
            ApplyPalette(next == 1);
        }

        private void ApplyPalette(bool isLight)
        {
            var theme = isLight ? ApplicationTheme.Light : ApplicationTheme.Dark;
            ApplicationThemeManager.Apply(theme);
            ApplicationAccentColorManager.Apply(Color.FromRgb(0x38, 0x98, 0xB8), theme);
            SetBrush("BgWindow", isLight ? "#F1F5F9" : "#0A0B0E");
            SetBrush("BgSidebar", isLight ? "#FFFFFF" : "#111318");
            SetBrush("BgCard", isLight ? "#FFFFFF" : "#111318");
            SetBrush("BgInput", isLight ? "#F8FAFC" : "#0A0B0E");
            SetBrush("BgConsole", isLight ? "#F1F5F9" : "#07080A");
            SetBrush("BorderSubtle", isLight ? "#CBD5E1" : "#222938");
            SetBrush("TextPrimary", isLight ? "#0F172A" : "#F1F5F9");
            SetBrush("TextSecondary", isLight ? "#475569" : "#94A3B8");
            SetBrush("TextMuted", isLight ? "#64748B" : "#64748B");
            SetBrush("AccentPrimary", isLight ? "#2C7A94" : "#3898B8");
            SetBrush("AccentHover", isLight ? "#24667C" : "#2C7A94");
            SetBrush("AccentSoft", isLight ? "#1F3898B8" : "#283898B8");
        }

        private void SetBrush(string key, string hex)
        {
            Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }

        private async void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ConfigureOrbitClient();
                await SaveCurrentConfigurationAsync();
                StartRefreshTimer();
                LogEvent("INFO", "Ustawienia zapisane.");
                ShowToast("Zapisano ustawienia", "Konfiguracja została zapisana lokalnie.");
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Błąd zapisu ustawień: {ex.Message}");
                ShowToast("Nie zapisano ustawień", ex.Message, true);
            }
        }

        private void BtnSelectOrbitCertificate_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Wybierz zaufany certyfikat CA",
                Filter = "Certyfikaty CA (*.cer;*.crt;*.pem)|*.cer;*.crt;*.pem|Wszystkie pliki (*.*)|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
                TxtOrbitCertificatePath.Text = dialog.FileName;
        }

        private void BtnClearOrbitCertificate_Click(object sender, RoutedEventArgs e) =>
            TxtOrbitCertificatePath.Clear();

        private static string OrbitSettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HomelabControlCenter",
            "orbit-settings.json");

        private async Task LoadApplicationSettingsAsync()
        {
            try
            {
                _configuration = await _configurationStore.LoadAsync();
                _configuration.Ssh ??= new SshConfiguration();
                _configuration.Updates ??= new UpdateConfiguration();
                if (!File.Exists(ConfigurationStore.ConfigurationPath) && File.Exists(OrbitSettingsPath))
                {
                    var legacy = JsonSerializer.Deserialize<OrbitConfiguration>(
                        await File.ReadAllTextAsync(OrbitSettingsPath));
                    if (legacy != null)
                        _configuration.Orbit = legacy;
                }

                Servers.Clear();
                foreach (var server in _configuration.Hosts)
                {
                    Servers.Add(new ServerNode
                    {
                        Name = server.Name,
                        IpAddress = server.IpAddress,
                        Username = server.Username,
                        Type = server.Type,
                        OsDisplayName = server.OsDisplayName,
                        MacAddress = server.MacAddress
                    });
                }

                TxtOrbitApiUrl.Text = _configuration.Orbit.ApiUrl;
                TxtOrbitCertificatePath.Text = _configuration.Orbit.TrustedCertificatePath;
                ChkAutoRefresh.IsChecked = _configuration.Monitoring.AutoRefreshEnabled;
                TxtRefreshInterval.Text = _configuration.Monitoring.RefreshIntervalSeconds.ToString();
                ChkMinimizeToTray.IsChecked = _configuration.Desktop.MinimizeToTray;
                ChkStartWithWindows.IsChecked = WindowsIntegrationService.StartWithWindows;
                CmbAppTheme.SelectedIndex =
                    string.Equals(_configuration.Desktop.Theme, "Light", StringComparison.OrdinalIgnoreCase)
                        ? 1
                        : 0;
                ChkMobileApiEnabled.IsChecked = _configuration.Mobile.Enabled;
                TxtMobileApiPort.Text = _configuration.Mobile.Port.ToString();
                TxtSshTimeout.Text = _configuration.Ssh.TimeoutSeconds.ToString();
                ChkUpdatesOnStartup.IsChecked = _configuration.Updates.CheckOnStartup;
                ChkIncludePrereleases.IsChecked = _configuration.Updates.IncludePrereleases;
                ConfigureOrbitClient();
                UpdateDockerEmptyState();
            }
            catch (Exception ex)
            {
                TxtOrbitStatus.Text = "Błąd ustawień Orbit";
                LogEvent("ERROR", $"Nie udało się wczytać ustawień: {ex.Message}");
                ShowToast("Błąd wczytywania ustawień", ex.Message, true);
            }
        }

        private async Task SaveCurrentConfigurationAsync(bool persistImmediately = true)
        {
            if (!int.TryParse(TxtRefreshInterval.Text, out int interval))
                interval = 30;
            interval = Math.Clamp(interval, 10, 3600);

            if (!int.TryParse(TxtMobileApiPort.Text, out int mobilePort))
                mobilePort = 8443;
            mobilePort = Math.Clamp(mobilePort, 1024, 65535);
            if (!int.TryParse(TxtSshTimeout.Text, out int sshTimeout))
                sshTimeout = 15;
            sshTimeout = Math.Clamp(sshTimeout, 1, 300);

            bool startWithWindows = ChkStartWithWindows.IsChecked == true;
            WindowsIntegrationService.SetStartWithWindows(startWithWindows);

            _configuration = new AppConfiguration
            {
                Hosts = Servers.Select(server => new ServerConfiguration
                {
                    Name = server.Name,
                    IpAddress = server.IpAddress,
                    Username = server.Username,
                    Type = server.Type,
                    OsDisplayName = server.OsDisplayName,
                    MacAddress = server.MacAddress
                }).ToList(),
                Orbit = new OrbitConfiguration
                {
                    ApiUrl = TxtOrbitApiUrl.Text.Trim(),
                    TrustedCertificatePath = TxtOrbitCertificatePath.Text.Trim()
                },
                Monitoring = new MonitoringConfiguration
                {
                    AutoRefreshEnabled = ChkAutoRefresh.IsChecked == true,
                    RefreshIntervalSeconds = interval
                },
                Desktop = new DesktopConfiguration
                {
                    MinimizeToTray = ChkMinimizeToTray.IsChecked == true,
                    StartWithWindows = startWithWindows,
                    Theme = CmbAppTheme.SelectedIndex == 1 ? "Light" : "Dark"
                },
                Mobile = new MobileConfiguration
                {
                    Enabled = ChkMobileApiEnabled.IsChecked == true,
                    Port = mobilePort
                },
                Ssh = new SshConfiguration
                {
                    TimeoutSeconds = sshTimeout
                },
                Updates = new UpdateConfiguration
                {
                    CheckOnStartup = ChkUpdatesOnStartup.IsChecked == true,
                    IncludePrereleases = ChkIncludePrereleases.IsChecked == true
                }
            };

            TxtRefreshInterval.Text = interval.ToString();
            TxtMobileApiPort.Text = mobilePort.ToString();
            TxtSshTimeout.Text = sshTimeout.ToString();
            if (persistImmediately)
                await _configurationStore.SaveAsync(_configuration);
        }

        private void ConfigureOrbitClient()
        {
            _orbitApi.Configure(TxtOrbitApiUrl.Text, TxtOrbitCertificatePath.Text);
        }

        private void OrbitOpenWeb_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ConfigureOrbitClient();
                Process.Start(new ProcessStartInfo
                {
                    FileName = _orbitApi.BaseUrl,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Nie można otworzyć panelu Orbit: {ex.Message}");
                ShowToast("Nie można otworzyć panelu", ex.Message, true);
            }
        }

        private void OrbitOpenContainer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.Tag is not string url || string.IsNullOrWhiteSpace(url))
                return;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Nie można otworzyć usługi: {ex.Message}");
                ShowToast("Nie można otworzyć usługi", ex.Message, true);
            }
        }

        private async void BtnOrbitConnect_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(TxtOrbitApiUrl.Text) ||
                string.IsNullOrWhiteSpace(TxtOrbitEmail.Text) ||
                string.IsNullOrWhiteSpace(TxtOrbitPassword.Password))
            {
                ShowToast("Uzupełnij dane Orbit", "Wymagany jest adres API, email i hasło.", true);
                return;
            }

            try
            {
                TxtOrbitStatus.Text = "Łączenie...";
                OrbitRefreshProgress.Visibility = Visibility.Visible;
                ConfigureOrbitClient();
                await _orbitApi.LoginAsync(TxtOrbitEmail.Text.Trim(), TxtOrbitPassword.Password);
                await RefreshOrbitContainersAsync();
                TxtOrbitStatus.Text = $"Połączono • {OrbitContainers.Count} kont.";
                LogEvent("INFO", $"Połączono Orbit API; pobrano {OrbitContainers.Count} usług.");
                ShowToast("Połączono z Orbit", $"Pobrano {OrbitContainers.Count} usług.");
            }
            catch (Exception ex)
            {
                TxtOrbitStatus.Text = "Błąd połączenia";
                UpdateDockerEmptyState();
                LogEvent("ERROR", $"Błąd Orbit API: {ex.Message}");
                ShowToast("Błąd połączenia z Orbit", ex.Message, true);
            }
            finally
            {
                OrbitRefreshProgress.Visibility = Visibility.Collapsed;
            }
        }

        private async Task RefreshOrbitContainersAsync()
        {
            var containers = await _orbitApi.GetContainersAsync();
            OrbitContainers.Clear();
            foreach (var container in containers)
                OrbitContainers.Add(container);
            UpdateDockerEmptyState();
        }

        private void UpdateDockerEmptyState()
        {
            if (DockerEmptyState == null)
                return;

            bool hasItems = OrbitContainers.Count > 0;
            DockerEmptyState.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            if (!hasItems)
            {
                bool isConnected = TxtOrbitStatus.Text.StartsWith("Połączono", StringComparison.OrdinalIgnoreCase);
                TxtDockerEmptyTitle.Text = isConnected
                    ? "Brak kontenerów do wyświetlenia"
                    : "Brak połączenia z Orbit API";
                TxtDockerEmptySubtitle.Text = isConnected
                    ? "Orbit API nie zwróciło żadnych kontenerów na tym hoście."
                    : "Skonfiguruj adres Orbit API, email i hasło w Ustawieniach lub kliknij poniżej, aby połączyć się i zarządzać kontenerami Docker.";
                BtnDockerEmptyAction.Content = isConnected ? "Odśwież" : "Połącz / Skonfiguruj";
            }
        }

        private void BtnDockerEmptyConfigure_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(TxtOrbitApiUrl.Text) &&
                !string.IsNullOrWhiteSpace(TxtOrbitEmail.Text) &&
                !string.IsNullOrWhiteSpace(TxtOrbitPassword.Password))
            {
                BtnOrbitConnect_Click(sender, e);
                return;
            }

            ShowView(ViewSettings);
            SetActiveButton(BtnNavSettings);
            ShowToast("Konfiguracja Orbit API", "Uzupełnij adres API, email i hasło, a następnie kliknij Połącz.");
        }

        private async void OrbitStart_Click(object sender, RoutedEventArgs e) =>
            await ExecuteOrbitActionAsync(sender, "start");

        private async void OrbitStop_Click(object sender, RoutedEventArgs e) =>
            await ExecuteOrbitActionAsync(sender, "stop");

        private async void OrbitRestart_Click(object sender, RoutedEventArgs e) =>
            await ExecuteOrbitActionAsync(sender, "restart");

        private async Task ExecuteOrbitActionAsync(object sender, string action)
        {
            if (sender is not FrameworkElement element || element.Tag is not string id) return;
            try
            {
                await _orbitApi.ExecuteContainerActionAsync(id, action);
                await RefreshOrbitContainersAsync();
                TxtOrbitStatus.Text = $"Połączono • {OrbitContainers.Count} kont.";
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Akcja kontenera {action}: {ex.Message}");
                ShowToast("Operacja Orbit nieudana", ex.Message, true);
            }
        }

        private async void BtnGenerateQr_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_mobileApi.IsRunning)
                    await StartMobileApiAsync();
                GeneratePairingQr();
                ShowToast("Nowy kod parowania", "Token jest jednorazowy i ważny przez 5 minut.");
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Nie udało się wygenerować kodu QR: {ex.Message}");
                ShowToast("Nie wygenerowano kodu QR", ex.Message, true);
            }
        }

        private void BtnCopyQrToken_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_currentPairingJson);
                ShowToast("Skopiowano dane QR", "Pełny payload JSON jest w schowku.");
            }
            catch (Exception ex)
            {
                ShowToast("Błąd kopiowania", ex.Message, true);
            }
        }

        private void OpenDevLabWeb_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "https://devlabstudy.ovh", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Nie można otworzyć strony: {ex.Message}");
                ShowToast("Nie można otworzyć strony", ex.Message, true);
            }
        }

        private void OpenExternalLink_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: string url } ||
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogEvent("ERROR", $"Nie można otworzyć linku {url}: {ex.Message}");
                ShowToast("Nie można otworzyć linku", ex.Message, true);
            }
        }

        private void BtnCopyContactEmail_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: string email } || string.IsNullOrWhiteSpace(email))
                return;
            try
            {
                Clipboard.SetText(email);
                ShowToast("Skopiowano e-mail", email);
            }
            catch (Exception ex)
            {
                ShowToast("Błąd kopiowania", ex.Message, true);
            }
        }

        private void Email_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is WpfTextBox tb)
            {
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = "mailto:" + tb.Text, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    ShowToast("Nie można otworzyć poczty", ex.Message, true);
                }
            }
        }

        private void BtnReportBug_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "mailto:bledy@devlabstudy.ovh", UseShellExecute = true });
            }
            catch
            {
                try
                {
                    Clipboard.SetText("bledy@devlabstudy.ovh");
                    ShowToast("Skopiowano adres wsparcia", "bledy@devlabstudy.ovh");
                }
                catch
                {
                    ShowToast("Wsparcie", "bledy@devlabstudy.ovh");
                }
            }
        }

        private void BtnNavMobile_Click(object sender, RoutedEventArgs e)
        {
            TxtMobileDiagnostics.Text = _mobileApi.GetDiagnostics();
            ShowView(ViewMobile);
            SetActiveButton(BtnNavMobile);
        }

        private void BtnNavSettings_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewSettings);
            SetActiveButton(BtnNavSettings);
        }

        private void ResetNavButtons()
        {
            Wpf.Ui.Controls.Button[] buttons =
                { BtnNavDashboard, BtnNavTools, BtnNavDocker, BtnNavDiagnostics, BtnNavMobile, BtnNavContact, BtnNavSettings };

            foreach (var btn in buttons)
            {
                btn.Appearance = ControlAppearance.Secondary;
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Brushes.Transparent;
                btn.BorderThickness = new Thickness(0);
                btn.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
            }
        }

        private void SetActiveButton(Wpf.Ui.Controls.Button btn)
        {
            ResetNavButtons();
            btn.Appearance = ControlAppearance.Secondary;
            btn.SetResourceReference(Control.BackgroundProperty, "AccentSoft");
            btn.SetResourceReference(Control.BorderBrushProperty, "AccentPrimary");
            btn.BorderThickness = new Thickness(3, 0, 0, 0);
            btn.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
        }

        private void HideAllViews()
        {
            ViewDashboard.Visibility = Visibility.Collapsed;
            ViewServerDetails.Visibility = Visibility.Collapsed;
            ViewTools.Visibility = Visibility.Collapsed;
            ViewDocker.Visibility = Visibility.Collapsed;
            ViewDiagnostics.Visibility = Visibility.Collapsed;
            ViewMobile.Visibility = Visibility.Collapsed;
            ViewSettings.Visibility = Visibility.Collapsed;
            ViewContact.Visibility = Visibility.Collapsed;
        }

        private void ShowView(UIElement view)
        {
            HideAllViews();
            view.Visibility = Visibility.Visible;
            view.Opacity = 0;
            if (view.RenderTransform is not TranslateTransform)
                view.RenderTransform = new TranslateTransform(0, 12);
            var transform = (TranslateTransform)view.RenderTransform;
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
            {
                From = 10,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            view.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        private void BtnNavDashboard_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewDashboard);
            SetActiveButton(BtnNavDashboard);
        }

        private void BtnNavTools_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewTools);
            SetActiveButton(BtnNavTools);
        }

        private void BtnNavDocker_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewDocker);
            SetActiveButton(BtnNavDocker);
        }

        private void BtnNavDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewDiagnostics);
            SetActiveButton(BtnNavDiagnostics);
        }

        private void BtnNavContact_Click(object sender, RoutedEventArgs e)
        {
            ShowView(ViewContact);
            SetActiveButton(BtnNavContact);
        }

        private async void BtnAddServer_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new AddServerWindow();
            dialog.Owner = this;

            if (dialog.ShowDialog() == true)
            {
                Servers.Add(new ServerNode
                {
                    Name = dialog.ServerName,
                    IpAddress = dialog.ServerIp,
                    Username = dialog.ServerUser,
                    Password = dialog.RememberPassword ? dialog.ServerPassword : string.Empty,
                    MacAddress = dialog.ServerMac,
                    RememberPassword = dialog.RememberPassword,
                    Type = "Server",
                    StatusText = "Oczekuje"
                });
                await SaveCurrentConfigurationAsync();
                _ = RefreshStatusesAsync();
                LogEvent("INFO", $"Dodano host {dialog.ServerName} ({dialog.ServerIp}).");
                ShowToast("Dodano host", dialog.ServerName);
            }
        }

        private async void BtnScanNetwork_Click(object sender, RoutedEventArgs e)
        {
            BtnScanNetwork.IsEnabled = false;
            BtnScanNetwork.Content = "Skanowanie...";
            RefreshProgress.IsIndeterminate = false;
            RefreshProgress.Minimum = 0;
            RefreshProgress.Maximum = 254;
            RefreshProgress.Value = 0;
            RefreshProgress.Visibility = Visibility.Visible;

            try
            {
                var adapter = NetworkScannerService.SelectPrimaryLanAdapter();
                if (adapter != null)
                {
                    LogEvent("INFO",
                        $"Skaner LAN: wybrano interfejs '{adapter.Name}' ({adapter.LocalIp}, brama {(string.IsNullOrEmpty(adapter.GatewayIp) ? "brak" : adapter.GatewayIp)}), podsieć {adapter.SubnetPrefix}.1–254.");
                }
                else
                {
                    LogEvent("WARN", "Skaner LAN: nie znaleziono fizycznej karty z prywatnym IPv4; odczytuję tylko ARP.");
                }

                var knownIps = new HashSet<string>(
                    Servers.Select(s => s.IpAddress.Trim()),
                    StringComparer.OrdinalIgnoreCase);

                var progress = new Progress<NetworkScanProgress>(p =>
                {
                    RefreshProgress.Maximum = Math.Max(1, p.Total);
                    RefreshProgress.Value = p.Scanned;
                    TxtRefreshStatus.Text = $"Skanowanie {p.SubnetLabel}... {p.Scanned}/{p.Total} | Znaleziono: {p.Found}";
                });

                var found = await NetworkScannerService.ScanLocalArpHostsAsync(knownIps, progress);
                LogEvent("INFO", $"Skaner LAN zakończony: wykryto {found.Count} nowych hostów.");

                if (found.Count == 0)
                {
                    TxtRefreshStatus.Text = "Skanowanie: brak nowych hostów";
                    ShowToast("Skanowanie sieci", "Nie wykryto nowych urządzeń w lokalnej podsieci.");
                    return;
                }

                TxtRefreshStatus.Text = $"Wykryto {found.Count} nowych hostów";
                var resultsWindow = new ScanResultsWindow(found) { Owner = this };
                if (resultsWindow.ShowDialog() != true || resultsWindow.SelectedHosts.Count == 0)
                    return;

                int addedCount = 0;
                foreach (var host in resultsWindow.SelectedHosts)
                {
                    if (Servers.Any(s => string.Equals(s.IpAddress, host.IpAddress, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string displayName = !string.IsNullOrWhiteSpace(host.Hostname) && host.Hostname != host.IpAddress
                        ? host.Hostname
                        : (!string.IsNullOrEmpty(host.Vendor) ? $"{host.Vendor} ({host.IpAddress})" : $"Host {host.IpAddress}");

                    Servers.Add(new ServerNode
                    {
                        Name = displayName,
                        IpAddress = host.IpAddress,
                        Username = "root",
                        MacAddress = host.MacAddress,
                        Type = host.DetectedOs,
                        RememberPassword = true,
                        StatusText = "Oczekuje"
                    });
                    addedCount++;
                }

                if (addedCount > 0)
                {
                    await SaveCurrentConfigurationAsync();
                    _ = RefreshStatusesAsync();
                    LogEvent("INFO", $"Dodano {addedCount} hostów ze skanera LAN.");
                    ShowToast("Dodano hosty", $"Dodano {addedCount} nowych urządzeń do listy.");
                }
            }
            catch (Exception ex)
            {
                TxtRefreshStatus.Text = "Błąd skanowania";
                LogEvent("ERROR", $"Skaner sieci: {ex.Message}");
                ShowToast("Błąd skanowania sieci", ex.Message, true);
            }
            finally
            {
                BtnScanNetwork.IsEnabled = true;
                BtnScanNetwork.Content = "Skanuj sieć";
                RefreshProgress.IsIndeterminate = true;
                RefreshProgress.Visibility = Visibility.Collapsed;
            }
        }

        private async void BtnWakeSelectedServer_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedServer != null)
                await WakeServerWithFeedbackAsync(_selectedServer);
        }

        private async void BtnWakeCard_Click(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is FrameworkElement element && element.DataContext is ServerNode server)
                await WakeServerWithFeedbackAsync(server);
        }

        private async void MenuWakeServer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem item && item.DataContext is ServerNode server)
                await WakeServerWithFeedbackAsync(server);
        }

        private async void MenuEditServer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.MenuItem item && item.DataContext is ServerNode server)
            {
                _selectedServer = server;
                BtnEditServer_Click(sender, e);
            }
        }

        private async Task WakeServerWithFeedbackAsync(ServerNode server)
        {
            if (string.IsNullOrWhiteSpace(server.MacAddress))
            {
                ShowToast("Brak adresu MAC", $"Uzupełnij MAC dla {server.Name} w oknie edycji.");
                _selectedServer = server;
                BtnEditServer_Click(this, new RoutedEventArgs());
                return;
            }

            try
            {
                var result = await WakeMobileHostAsync(server.IpAddress, null, CancellationToken.None);
                ShowToast("Wake-on-LAN wysłany", $"{server.Name} ({result.MacAddress})");
            }
            catch (Exception ex)
            {
                ShowToast("Błąd Wake-on-LAN", ex.Message);
            }
        }

        private async void BtnEditServer_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedServer == null) return;

            var dialog = new AddServerWindow(_selectedServer) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            _selectedServer.Name = dialog.ServerName;
            _selectedServer.IpAddress = dialog.ServerIp;
            _selectedServer.Username = dialog.ServerUser;
            _selectedServer.MacAddress = dialog.ServerMac;
            _selectedServer.RememberPassword = dialog.RememberPassword;
            if (!dialog.RememberPassword)
                _selectedServer.Password = string.Empty;
            else if (!dialog.KeepExistingPassword)
                _selectedServer.Password = dialog.ServerPassword;

            TxtSelectedServerName.Text = _selectedServer.Name;
            TxtSelectedServerIp.Text = "IP Address: " + _selectedServer.IpAddress + " | User: " + _selectedServer.Username;

            await SaveCurrentConfigurationAsync();
            _ = RefreshStatusesAsync();
            LogEvent("INFO", $"Zaktualizowano host {_selectedServer.Name} ({_selectedServer.IpAddress}).");
            ShowToast("Zapisano zmiany", _selectedServer.Name);
        }

        private void ServerCard_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
                return;
            if (sender is FrameworkElement element && element.DataContext is ServerNode server)
            {
                _selectedServer = server;
                TxtSelectedServerName.Text = server.Name;
                TxtSelectedServerIp.Text = "IP Address: " + server.IpAddress + " | User: " + server.Username;

                ShowView(ViewServerDetails);
            }
        }

        private void BtnBackToDashboard_Click(object sender, RoutedEventArgs e)
        {
            DisconnectSsh();
            ShowView(ViewDashboard);
            SetActiveButton(BtnNavDashboard);
        }

        private void UpdateSshConnectionUi(bool connected)
        {
            TxtTerminalStatus.Text = connected ? "[POŁĄCZONO]" : "[Rozłączony]";
            if (BtnConnectSsh != null)
            {
                BtnConnectSsh.Content = connected ? "Rozłącz" : "Połącz SSH";
                BtnConnectSsh.Appearance = connected ? ControlAppearance.Secondary : ControlAppearance.Primary;
                BtnConnectSsh.SetResourceReference(Control.BackgroundProperty, connected ? "BgCard" : "AccentPrimary");
                BtnConnectSsh.SetResourceReference(Control.BorderBrushProperty, connected ? "BorderSubtle" : "AccentPrimary");
                BtnConnectSsh.Foreground = connected ? (Brush)FindResource("TextPrimary") : Brushes.White;
            }
        }

        private void DisconnectSsh()
        {
            try
            {
                _activeCommandCts?.Cancel();
                _activeSshCommand?.CancelAsync();
            }
            catch { }

            if (_sshClient != null)
            {
                try
                {
                    if (_sshClient.IsConnected)
                        _sshClient.Disconnect();
                    _sshClient.Dispose();
                }
                catch { }
                _sshClient = null;
            }

            UpdateSshConnectionUi(false);
        }

        private void BtnOpenExternalTerminal_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedServer == null)
            {
                ShowToast("Brak wybranego serwera", "Wybierz serwer z listy.", true);
                return;
            }

            string host = _selectedServer.IpAddress.Trim();
            string user = _selectedServer.Username.Trim();
            if (!SshInputValidator.IsValidHostOrIp(host, out host))
            {
                ShowToast("Nieprawidłowy host", "Adres IP lub nazwa hosta zawiera niedozwolone znaki.", true);
                return;
            }

            string target = string.IsNullOrWhiteSpace(user) ? host : $"{user}@{host}";
            try
            {
                // Prefer Windows Terminal (wt.exe) when installed, fallback to PowerShell window.
                var wtPsi = new ProcessStartInfo
                {
                    FileName = "wt.exe",
                    UseShellExecute = false
                };
                wtPsi.ArgumentList.Add("ssh");
                wtPsi.ArgumentList.Add(target);
                Process.Start(wtPsi);
                LogEvent("INFO", $"Otwarto zewnętrzny terminal SSH (Windows Terminal): {target}");
                ShowToast("Otwarto Windows Terminal", target);
            }
            catch
            {
                try
                {
                    var psPsi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        UseShellExecute = true
                    };
                    psPsi.ArgumentList.Add("-NoExit");
                    psPsi.ArgumentList.Add("-Command");
                    psPsi.ArgumentList.Add($"ssh {target}");
                    Process.Start(psPsi);
                    LogEvent("INFO", $"Otwarto zewnętrzny terminal SSH (PowerShell): {target}");
                    ShowToast("Otwarto PowerShell", target);
                }
                catch (Exception ex)
                {
                    LogEvent("ERROR", $"Nie udało się uruchomić zewnętrznego terminala: {ex.Message}");
                    ShowToast("Błąd uruchamiania terminala", ex.Message, true);
                }
            }
        }

        private static string StripAnsiCodes(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;
            string cleaned = AnsiEscapeRegex.Replace(input, string.Empty);
            cleaned = cleaned.Replace("\r\n", "\n").Replace("\r", "\n");
            return cleaned;
        }

        private static bool IsInteractiveFullScreenCommand(string command, out string matchedTool)
        {
            matchedTool = string.Empty;
            string[] tokens = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                return false;

            int idx = 0;
            if (string.Equals(tokens[idx], "sudo", StringComparison.OrdinalIgnoreCase))
                idx++;
            if (idx >= tokens.Length)
                return false;

            string bin = Path.GetFileName(tokens[idx]);
            if (InteractiveFullScreenCommands.Contains(bin))
            {
                matchedTool = bin;
                return true;
            }
            return false;
        }

        private async void BtnConnectSsh_Click(object sender, RoutedEventArgs e)
        {
            if (_sshClient != null && _sshClient.IsConnected)
            {
                DisconnectSsh();
                TxtTerminalOutput.Text += "[SSH] Rozłączono sesję.\n";
                TxtTerminalOutput.ScrollToEnd();
                return;
            }

            if (_selectedServer == null) return;
            string password = _selectedServer.Password;

            if (string.IsNullOrEmpty(password))
            {
                string input = ShowDevLabInput("Autoryzacja SSH", "Wprowadź hasło SSH dla " + _selectedServer.Username + "@");
                if (string.IsNullOrEmpty(input)) return;
                password = input;
            }

            TxtTerminalStatus.Text = "[Łączenie...]";
            TxtTerminalOutput.Text += "[SSH] Łączenie z " + _selectedServer.Username + "@" + _selectedServer.IpAddress + "...\n";

            await Task.Run(() =>
            {
                try
                {
                    int timeoutSeconds = Math.Clamp(_configuration.Ssh.TimeoutSeconds, 1, 300);
                    _sshClient = new SshClient(_selectedServer.IpAddress, _selectedServer.Username, password);
                    // TOFU: zapamiętaj odcisk klucza hosta przy 1. połączeniu, odrzuć przy zmianie.
                    string hostForKey = _selectedServer.IpAddress;
                    new KnownHostsStore().Attach(_sshClient, hostForKey, 22, (verdict, fingerprint, known) =>
                    {
                        string msg = verdict switch
                        {
                            HostKeyVerdict.NewHostTrusted => "[SSH] Nowy host – zapisano odcisk klucza: " + fingerprint + "\n",
                            HostKeyVerdict.Mismatch => "[SSH BŁĄD] ODCISK KLUCZA HOSTA SIĘ ZMIENIŁ (możliwy atak MITM)!\n    zapisany: " + known + "\n    otrzymany: " + fingerprint + "\n    Połączenie przerwane. Jeśli zmiana jest zamierzona, usuń wpis z " + System.IO.Path.Combine(ConfigurationStore.DataDirectory, "known_hosts.json") + "\n",
                            _ => string.Empty
                        };
                        if (msg.Length > 0)
                            Dispatcher.Invoke(() => TxtTerminalOutput.Text += msg);
                    });
                    _sshClient.ConnectionInfo.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
                    _sshClient.Connect();

                    string detectedOs = DetectRemoteOsDisplayName(_sshClient);
                    ServerNode? connectedServer = _selectedServer;

                    Dispatcher.Invoke(() =>
                    {
                        UpdateSshConnectionUi(true);
                        if (connectedServer != null && !string.IsNullOrWhiteSpace(detectedOs) &&
                            !string.Equals(connectedServer.OsDisplayName, detectedOs, StringComparison.Ordinal))
                        {
                            connectedServer.OsDisplayName = detectedOs;
                            _ = SaveCurrentConfigurationAsync(persistImmediately: true);
                        }
                        TxtTerminalOutput.Text += "[SSH] Połączono pomyślnie z " + _selectedServer.Name +
                            (string.IsNullOrWhiteSpace(detectedOs) ? string.Empty : $" ({detectedOs})") + "!\n\n";
                        TxtTerminalOutput.ScrollToEnd();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        UpdateSshConnectionUi(false);
                        TxtTerminalStatus.Text = "[BŁĄD]";
                        TxtTerminalOutput.Text += "[SSH ERROR] " + ex.Message + "\n";
                        TxtTerminalOutput.ScrollToEnd();
                    });
                }
            });
        }

        private static string DetectRemoteOsDisplayName(SshClient client)
        {
            try
            {
                using var cmd = client.CreateCommand(
                    "sh -c 'if command -v pveversion >/dev/null 2>&1; then pveversion 2>/dev/null; fi; " +
                    "if [ -r /etc/os-release ]; then . /etc/os-release 2>/dev/null; printf \"%s|%s|%s\\n\" \"$NAME\" \"$VERSION_ID\" \"$PRETTY_NAME\"; fi'");
                cmd.CommandTimeout = TimeSpan.FromSeconds(4);
                string output = cmd.Execute();
                return ParseRemoteOsDisplayName(output);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ParseRemoteOsDisplayName(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string line in lines)
            {
                if (line.StartsWith("pve-manager/", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = line.Split('/');
                    if (parts.Length >= 2)
                    {
                        string[] verSegments = parts[1].Split('.');
                        if (verSegments.Length >= 2)
                            return $"Proxmox VE {verSegments[0]}.{verSegments[1]}";
                        if (verSegments.Length == 1 && !string.IsNullOrWhiteSpace(verSegments[0]))
                            return $"Proxmox VE {verSegments[0]}";
                    }
                    return "Proxmox VE";
                }
            }

            foreach (string line in lines)
            {
                if (!line.Contains('|'))
                    continue;

                string[] fields = line.Split('|');
                string rawName = fields.Length > 0 ? fields[0].Trim() : string.Empty;
                string versionId = fields.Length > 1 ? fields[1].Trim() : string.Empty;
                string prettyName = fields.Length > 2 ? fields[2].Trim() : string.Empty;

                if (!string.IsNullOrWhiteSpace(rawName))
                {
                    string shortName = rawName
                        .Replace(" GNU/Linux", string.Empty, StringComparison.OrdinalIgnoreCase)
                        .Replace(" Linux", string.Empty, StringComparison.OrdinalIgnoreCase)
                        .Trim();

                    if (!string.IsNullOrWhiteSpace(versionId))
                    {
                        string[] verParts = versionId.Split('.');
                        string shortVersion = verParts.Length >= 2 && shortName.Equals("Ubuntu", StringComparison.OrdinalIgnoreCase)
                            ? $"{verParts[0]}.{verParts[1]}"
                            : versionId;
                        return $"{shortName} {shortVersion}";
                    }

                    return shortName;
                }

                if (!string.IsNullOrWhiteSpace(prettyName))
                    return prettyName;
            }

            return string.Empty;
        }

        private async void TxtCommandInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Up)
            {
                if (_commandHistory.Count > 0)
                {
                    if (_historyIndex < 0)
                        _historyIndex = _commandHistory.Count;
                    _historyIndex = Math.Max(0, _historyIndex - 1);
                    TxtCommandInput.Text = _commandHistory[_historyIndex];
                    TxtCommandInput.CaretIndex = TxtCommandInput.Text.Length;
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down)
            {
                if (_commandHistory.Count > 0 && _historyIndex >= 0)
                {
                    _historyIndex++;
                    if (_historyIndex >= _commandHistory.Count)
                    {
                        _historyIndex = _commandHistory.Count;
                        TxtCommandInput.Clear();
                    }
                    else
                    {
                        TxtCommandInput.Text = _commandHistory[_historyIndex];
                        TxtCommandInput.CaretIndex = TxtCommandInput.Text.Length;
                    }
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_activeSshCommand != null || (_activeCommandCts != null && !_activeCommandCts.IsCancellationRequested))
                {
                    try
                    {
                        _activeCommandCts?.Cancel();
                        _activeSshCommand?.CancelAsync();
                    }
                    catch { }
                    TxtTerminalOutput.Text += "^C\n";
                    TxtTerminalOutput.ScrollToEnd();
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(TxtCommandInput.Text))
            {
                e.Handled = true;
                string cmd = TxtCommandInput.Text.Trim();
                if (_commandHistory.Count == 0 || !string.Equals(_commandHistory[^1], cmd, StringComparison.Ordinal))
                    _commandHistory.Add(cmd);
                _historyIndex = _commandHistory.Count;

                TxtCommandInput.Clear();
                TxtTerminalOutput.Text += "root@node:~# " + cmd + "\n";
                TxtTerminalOutput.ScrollToEnd();
                await RunSshCommandAsync(cmd);
            }
        }

        private async Task<string> RunSshCommandAsync(string command)
        {
            if (_sshClient == null || !_sshClient.IsConnected)
            {
                TxtTerminalOutput.Text += "[ERROR] Brak połączenia SSH.\n";
                return string.Empty;
            }

            if (IsInteractiveFullScreenCommand(command, out string tool))
            {
                TxtTerminalOutput.Text +=
                    $"[INFO] Polecenie '{tool}' wymaga pełnego terminala PTY/VT100 (np. edytor lub widok pełnoekranowy).\n" +
                    "Użyj przycisku „Otwórz w Windows Terminal” powyżej, aby uruchomić prawdziwą sesję SSH z pełną obsługą kolorów, klawiszy i Ctrl+C.\n\n";
                TxtTerminalOutput.ScrollToEnd();
                return string.Empty;
            }

            using var cts = new CancellationTokenSource();
            _activeCommandCts = cts;

            return await Task.Run(() =>
            {
                try
                {
                    var cmd = _sshClient.CreateCommand(command);
                    cmd.CommandTimeout = TimeSpan.FromSeconds(
                        Math.Clamp(_configuration.Ssh.TimeoutSeconds, 1, 300));
                    _activeSshCommand = cmd;

                    string rawOut = cmd.Execute();
                    string rawErr = cmd.Error ?? string.Empty;
                    string cleaned = StripAnsiCodes(rawOut);
                    string cleanedErr = StripAnsiCodes(rawErr);

                    string combined = string.IsNullOrEmpty(cleanedErr)
                        ? cleaned
                        : $"{cleaned}{(cleaned.EndsWith('\n') || cleaned.Length == 0 ? "" : "\n")}[STDERR] {cleanedErr}";

                    Dispatcher.Invoke(() =>
                    {
                        if (!cts.IsCancellationRequested)
                            TxtTerminalOutput.Text += combined + (combined.EndsWith('\n') ? "" : "\n");
                        TxtTerminalOutput.ScrollToEnd();
                    });
                    return combined;
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (!cts.IsCancellationRequested)
                            TxtTerminalOutput.Text += "[EXEC ERROR] " + StripAnsiCodes(ex.Message) + "\n";
                        TxtTerminalOutput.ScrollToEnd();
                    });
                    return string.Empty;
                }
                finally
                {
                    _activeSshCommand = null;
                    if (ReferenceEquals(_activeCommandCts, cts))
                        _activeCommandCts = null;
                }
            }, cts.Token);
        }

        private async void BtnRunSystemDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            BtnRunSystemDiagnostics.IsEnabled = false;
            TxtDiagnosticsOutput.Text = "[DIAGNOSTYKA] Skanowanie podzespołów WMI...\n\n";

            try
            {
                await Task.Run(() =>
                {
                    StringBuilder report = new StringBuilder();
                    report.AppendLine("=== KOMPLEKSOWY RAPORT DIAGNOSTYCZNY SYSTEMU ===");
                    report.AppendLine("Data generowania: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm"));
                    report.AppendLine();

                    try
                    {
                        string osCaption = Environment.OSVersion.ToString();
                        string osBuild = string.Empty;
                        string osLastBoot = "Brak danych";
                        long totalVisibleMemoryKb = 0;
                        long freePhysicalMemoryKb = 0;

                        using (var searcher = new ManagementObjectSearcher("select Caption,TotalVisibleMemorySize,FreePhysicalMemory,LastBootUpTime,BuildNumber from Win32_OperatingSystem"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                string caption = obj["Caption"]?.ToString()?.Trim() ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(caption))
                                    osCaption = caption;
                                osBuild = Value(obj["BuildNumber"]);
                                totalVisibleMemoryKb = ReadInt64(obj["TotalVisibleMemorySize"]);
                                freePhysicalMemoryKb = ReadInt64(obj["FreePhysicalMemory"]);
                                osLastBoot = FormatWmiDate(obj["LastBootUpTime"], includeTime: true);
                            }
                        }

                        report.AppendLine("Podsumowanie systemu operacyjnego:");
                        report.AppendLine("    • Nazwa komputera: " + Environment.MachineName);
                        report.AppendLine("    • Zalogowany użytkownik: " + Environment.UserName);
                        report.AppendLine("    • System operacyjny: " + osCaption);
                        if (!string.IsNullOrWhiteSpace(osBuild) && osBuild != "Brak danych")
                            report.AppendLine("    • Numer kompilacji Windows: " + osBuild);
                        report.AppendLine("    • Katalog systemowy: " + Environment.SystemDirectory);
                        report.AppendLine("    • Liczba procesorów logicznych: " + Environment.ProcessorCount);
                        report.AppendLine("    • Czas pracy systemu: " + FormatDuration(TimeSpan.FromMilliseconds(Environment.TickCount64)));
                        report.AppendLine("    • Wersja 64-bit: " + (Environment.Is64BitOperatingSystem ? "Tak" : "Nie"));
                        report.AppendLine();

                        report.AppendLine("Pamięć systemowa i uruchomienie:");
                        report.AppendLine("    • Pamięć dostępna dla systemu: " + FormatBytes(totalVisibleMemoryKb * 1024));
                        report.AppendLine("    • Pamięć wolna: " + FormatBytes(freePhysicalMemoryKb * 1024));
                        report.AppendLine("    • Ostatnie uruchomienie: " + osLastBoot);
                        report.AppendLine();

                        report.AppendLine("Procesor (CPU):");
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_Processor"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                report.AppendLine("    • Model: " + Value(obj["Name"]));
                                report.AppendLine("    • Producent: " + Value(obj["Manufacturer"]));
                                report.AppendLine("    • Liczba rdzeni fizycznych: " + Value(obj["NumberOfCores"]));
                                report.AppendLine("    • Liczba wątków logicznych: " + Value(obj["NumberOfLogicalProcessors"]));
                                report.AppendLine("    • Maksymalne taktowanie: " + Value(obj["MaxClockSpeed"]) + " MHz");
                                report.AppendLine("    • Architektura: " + MapCpuArchitecture(obj["Architecture"]));
                            }
                        }
                        report.AppendLine();

                        report.AppendLine("Płyta główna i BIOS:");
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_BaseBoard"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                report.AppendLine("    • Producent płyty: " + Value(obj["Manufacturer"]));
                                report.AppendLine("    • Model/Produkt: " + Value(obj["Product"]));
                                report.AppendLine("    • Numer seryjny: " + Value(obj["SerialNumber"]));
                            }
                        }
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_BIOS"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                report.AppendLine("    • Wersja BIOS: " + Value(obj["SMBIOSBIOSVersion"]));
                                report.AppendLine("    • Data wydania BIOS: " + FormatWmiDate(obj["ReleaseDate"], includeTime: false));
                            }
                        }
                        report.AppendLine();

                        report.AppendLine("Pamięć operacyjna (RAM):");
                        long totalRam = 0;
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_PhysicalMemory"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                long capacity = ReadInt64(obj["Capacity"]);
                                totalRam += capacity;
                                report.AppendLine("    • Moduł RAM: " + FormatBytes(capacity) + " (" + Value(obj["Speed"]) + " MHz) - " + Value(obj["Manufacturer"]));
                                report.AppendLine("    • Numer seryjny RAM: " + Value(obj["SerialNumber"]));
                            }
                        }
                        report.AppendLine("    • Całkowita pamięć RAM: " + FormatBytes(totalRam));
                        report.AppendLine();

                        report.AppendLine("Karta graficzna (GPU):");
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_VideoController"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                string gpuName = Value(obj["Name"]);
                                long vramBytes = GetGpuMemoryBytesFromRegistry(gpuName);
                                if (vramBytes <= 0)
                                {
                                    try { vramBytes = Convert.ToInt64(obj["AdapterRAM"]); } catch { }
                                }
                                report.AppendLine("    • Model GPU: " + gpuName);
                                report.AppendLine("    • Sterownik: " + Value(obj["DriverVersion"]));
                                if (vramBytes > 0)
                                {
                                    double vramGb = vramBytes / (1024.0 * 1024.0 * 1024.0);
                                    string vramText = Math.Abs(vramGb - Math.Round(vramGb)) < 0.05
                                        ? $"{Math.Round(vramGb):0} GB"
                                        : $"{vramGb:0.0} GB";
                                    report.AppendLine("    • VRAM: " + vramText);
                                }
                            }
                        }
                        report.AppendLine();

                        report.AppendLine("Dyski i pamięć masowa:");
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_DiskDrive"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                long size = ReadInt64(obj["Size"]);
                                report.AppendLine("    • Dysk: " + Value(obj["Model"]) + " (" + FormatBytes(size) + ") - Interfejs: " + Value(obj["InterfaceType"]) + ", Firmware: " + Value(obj["FirmwareRevision"]));
                                report.AppendLine("    • Numer seryjny dysku: " + Value(obj["SerialNumber"]));
                            }
                        }
                        report.AppendLine();

                        report.AppendLine("Woluminy i miejsce na dyskach:");
                        foreach (DriveInfo drive in DriveInfo.GetDrives())
                        {
                            try
                            {
                                if (!drive.IsReady) continue;
                                report.AppendLine("    • " + drive.Name + " [" + drive.DriveFormat + "]: " +
                                    FormatBytes(drive.TotalSize) + " łącznie, " + FormatBytes(drive.AvailableFreeSpace) + " wolne");
                            }
                            catch (IOException ex)
                            {
                                report.AppendLine("    • " + drive.Name + ": niedostępny (" + ex.Message + ")");
                            }
                        }
                        report.AppendLine();

                        report.AppendLine("Interfejsy sieciowe:");
                        using (var searcher = new ManagementObjectSearcher("select * from Win32_NetworkAdapterConfiguration where IPEnabled = True"))
                        {
                            foreach (var obj in searcher.Get())
                            {
                                report.AppendLine("    • Adapter: " + Value(obj["Description"]));
                                string[]? ipAddresses = obj["IPAddress"] as string[];
                                if (ipAddresses != null && ipAddresses.Length > 0)
                                {
                                    foreach (string ipAddress in ipAddresses)
                                        report.AppendLine("        ◦ Adres IP: " + ipAddress);
                                }
                                string[]? gateways = obj["DefaultIPGateway"] as string[];
                                if (gateways != null && gateways.Length > 0)
                                    report.AppendLine("        ◦ Brama: " + string.Join(", ", gateways));
                                string[]? dnsServers = obj["DNSServerSearchOrder"] as string[];
                                string dnsText = dnsServers != null && dnsServers.Length > 0
                                    ? string.Join(", ", dnsServers)
                                    : "—";
                                report.AppendLine("        ◦ DNS: " + dnsText);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine("[BŁĄD DIAGNOSTYKI]: " + ex.Message);
                        report.AppendLine("Część danych mogła nie być dostępna przez uprawnienia lub usługę WMI.");
                    }

                    Dispatcher.Invoke(() => TxtDiagnosticsOutput.Text = report.ToString());
                });
            }
            catch (Exception ex)
            {
                TxtDiagnosticsOutput.Text += "\n[BŁĄD] Nie udało się wygenerować raportu: " + ex.Message + "\n";
            }
            finally
            {
                BtnRunSystemDiagnostics.IsEnabled = true;
            }
        }

        private static string FormatWmiDate(object? raw, bool includeTime)
        {
            string text = raw?.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                return "Brak danych";

            try
            {
                DateTime dt = ManagementDateTimeConverter.ToDateTime(text);
                return dt.ToString(includeTime ? "dd.MM.yyyy HH:mm" : "dd.MM.yyyy");
            }
            catch
            {
                return text;
            }
        }

        private static string MapCpuArchitecture(object? raw)
        {
            if (raw == null)
                return "Brak danych";

            return raw.ToString()?.Trim() switch
            {
                "0" => "x86",
                "1" => "MIPS",
                "2" => "Alpha",
                "3" => "PowerPC",
                "5" => "ARM",
                "6" => "Itanium (ia64)",
                "9" => "x64 (AMD64)",
                "12" => "ARM64",
                var other => string.IsNullOrWhiteSpace(other) ? "Brak danych" : other
            };
        }

        private static long GetGpuMemoryBytesFromRegistry(string gpuName)
        {
            try
            {
                using var baseKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (baseKey == null)
                    return 0;

                long fallbackMax = 0;
                foreach (string subKeyName in baseKey.GetSubKeyNames())
                {
                    if (!subKeyName.All(char.IsDigit))
                        continue;

                    using var subKey = baseKey.OpenSubKey(subKeyName);
                    if (subKey == null)
                        continue;

                    object? rawMem = subKey.GetValue("HardwareInformation.qwMemorySize");
                    long memBytes = rawMem switch
                    {
                        long l => l,
                        int i => i,
                        byte[] bytes when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
                        byte[] bytes when bytes.Length == 4 => BitConverter.ToUInt32(bytes, 0),
                        _ => 0
                    };
                    if (memBytes <= 0)
                        continue;

                    string driverDesc = subKey.GetValue("DriverDesc")?.ToString() ?? string.Empty;
                    string adapterString = subKey.GetValue("HardwareInformation.AdapterString")?.ToString() ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(gpuName) &&
                        (string.Equals(driverDesc, gpuName, StringComparison.OrdinalIgnoreCase) ||
                         driverDesc.Contains(gpuName, StringComparison.OrdinalIgnoreCase) ||
                         gpuName.Contains(driverDesc, StringComparison.OrdinalIgnoreCase) ||
                         adapterString.Contains(gpuName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return memBytes;
                    }

                    if (memBytes > fallbackMax)
                        fallbackMax = memBytes;
                }

                return fallbackMax;
            }
            catch
            {
                return 0;
            }
        }

        private static string Value(object? value)
        {
            return value == null || string.IsNullOrWhiteSpace(value.ToString()) ? "Brak danych" : value.ToString()!;
        }

        private static long ReadInt64(object? value)
        {
            return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "Brak danych";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int unit = 0;
            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }
            return size.ToString("0.##") + " " + units[unit];
        }

        private static string FormatDuration(TimeSpan duration)
        {
            return duration.Days + " d " + duration.Hours + " h " + duration.Minutes + " min";
        }

        private void BtnCopyDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(TxtDiagnosticsOutput.Text);
                ShowToast("Skopiowano raport", "Pełny raport diagnostyczny znajduje się w schowku.");
            }
            catch (Exception ex)
            {
                ShowToast("Nie skopiowano raportu", ex.Message, true);
            }
        }

        private async void BtnStartNetworkScan_Click(object sender, RoutedEventArgs e)
        {
            if (!TryParseNetwork(TxtScanSubnet.Text.Trim(), out uint networkAddress, out uint broadcastAddress, out int prefixLength))
            {
                ShowToast("Nieprawidłowa podsieć", "Użyj formatu adres/prefiks, np. 192.168.1.0/24.", true);
                return;
            }

            BtnStartNetworkScan.IsEnabled = false;
            NetworkScanProgress.Visibility = Visibility.Visible;
            TxtScanProgress.Text = "[Skanowanie...]";
            TxtNetworkScanOutput.Text = "[SKANER] Skanowanie " + UInt32ToIp(networkAddress) + "/" + prefixLength + "...\n\n";

            try
            {
                await Task.Run(() =>
                {
                    uint firstHost = networkAddress + 1;
                    uint lastHost = broadcastAddress - 1;
                    if (lastHost < firstHost) return;

                    Parallel.For((long)firstHost, (long)lastHost + 1, new ParallelOptions { MaxDegreeOfParallelism = 32 }, address =>
                    {
                        string ip = UInt32ToIp((uint)address);
                        using (Ping p = new Ping())
                        {
                            try
                            {
                                var pingSw = Stopwatch.StartNew();
                                var reply = p.Send(ip, 350);
                                pingSw.Stop();
                                if (reply.Status == IPStatus.Success &&
                                    reply.Address != null &&
                                    reply.Address.ToString() == ip)
                                {
                                    long rtt = reply.RoundtripTime > 0 ? reply.RoundtripTime : pingSw.ElapsedMilliseconds;
                                    string rttText = rtt == 0 ? "<1 ms" : $"{rtt} ms";
                                    Dispatcher.Invoke(() =>
                                    {
                                        TxtNetworkScanOutput.Text += $"[ONLINE] {ip} (RTT: {rttText})\n";
                                        TxtNetworkScanOutput.ScrollToEnd();
                                    });
                                }
                            }
                            catch (PingException) { }
                        }
                    });
                });

                TxtNetworkScanOutput.Text += "\n[ZAKOŃCZONO] Skanowanie podsieci.\n";
                TxtScanProgress.Text = "[Gotowy]";
            }
            catch (Exception ex)
            {
                TxtNetworkScanOutput.Text += "\n[BŁĄD] " + ex.Message + "\n";
                TxtScanProgress.Text = "[Błąd]";
            }
            finally
            {
                BtnStartNetworkScan.IsEnabled = true;
                NetworkScanProgress.Visibility = Visibility.Collapsed;
            }
        }

        private static bool IsVirtualOrTunnelAdapter(NetworkInterface adapter)
        {
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback)
                return true;

            string combined = $"{adapter.Name} {adapter.Description}";
            string[] virtualMarkers =
            {
                "vEthernet", "Hyper-V", "WSL", "Docker", "VMware", "VirtualBox",
                "TAP-Windows", "Tailscale", "ZeroTier", "WireGuard", "Hamachi", "Loopback"
            };
            return virtualMarkers.Any(marker => combined.Contains(marker, StringComparison.OrdinalIgnoreCase));
        }

        private static List<(string Network, int PrefixLength, string Address, int Priority)> GetCandidateLanNetworks()
        {
            var candidates = new List<(string Network, int PrefixLength, string Address, int Priority)>();
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties properties = adapter.GetIPProperties();
                bool hasGateway = properties.GatewayAddresses.Any(gateway =>
                    gateway.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(gateway.Address));

                bool isVirtual = IsVirtualOrTunnelAdapter(adapter);
                int priority = (isVirtual ? 10 : 0)
                    + (hasGateway ? 0 : 5)
                    + (adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 ? 0 : 2);

                foreach (UnicastIPAddressInformation address in properties.UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask == null || IPAddress.IsLoopback(address.Address))
                        continue;

                    int prefixLength = CountMaskBits(address.IPv4Mask);
                    if (prefixLength < 1 || prefixLength > 30) continue;

                    uint ip = IpToUInt32(address.Address);
                    uint mask = IpToUInt32(address.IPv4Mask);
                    string network = UInt32ToIp(ip & mask);
                    candidates.Add((network, prefixLength, address.Address.ToString(), priority));
                }
            }

            return candidates
                .OrderBy(c => c.Priority)
                .ToList();
        }

        private static bool TryDetectLocalNetwork(out string network, out int prefixLength, out string localAddress)
        {
            var best = GetCandidateLanNetworks().FirstOrDefault();
            if (!string.IsNullOrEmpty(best.Address))
            {
                network = best.Network;
                prefixLength = best.PrefixLength;
                localAddress = best.Address;
                return true;
            }

            network = string.Empty;
            localAddress = string.Empty;
            prefixLength = 0;
            return false;
        }

        private static bool TryParseNetwork(string value, out uint network, out uint broadcast, out int prefixLength)
        {
            network = 0;
            broadcast = 0;
            prefixLength = 0;
            string[] parts = value.Split('/', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out IPAddress? address) ||
                address.AddressFamily != AddressFamily.InterNetwork || !int.TryParse(parts[1], out prefixLength) ||
                prefixLength < 1 || prefixLength > 30)
                return false;

            uint mask = uint.MaxValue << (32 - prefixLength);
            network = IpToUInt32(address) & mask;
            broadcast = network | ~mask;
            return true;
        }

        private static int CountMaskBits(IPAddress mask)
        {
            uint value = IpToUInt32(mask);
            int count = 0;
            while (value != 0)
            {
                count += (int)(value & 1);
                value >>= 1;
            }
            return count;
        }

        private static uint IpToUInt32(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }

        private static string UInt32ToIp(uint address)
        {
            return string.Join(".", (address >> 24) & 255, (address >> 16) & 255, (address >> 8) & 255, address & 255);
        }

        private bool TryValidateHost(string input, string title, out string normalized)
        {
            if (SshInputValidator.IsValidHostOrIp(input, out normalized)) return true;
            ShowToolInputError(title, "Nieprawidłowy adres IP lub nazwa hosta. Dozwolone: poprawny IPv4/IPv6 albo nazwa domenowa (litery, cyfry, '-', '.').");
            return false;
        }

        private void ShowToolInputError(string title, string message)
        {
            TxtTerminalOutput.Text += "[TOOL BŁĄD] " + message + "\n";
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private async void BtnToolPing_Click(object sender, RoutedEventArgs e)
        {
            string target = ShowDevLabInput("Ping Test", "Podaj adres IP lub domenę do spingowania:");
            if (!string.IsNullOrEmpty(target))
            {
                if (!TryValidateHost(target, "Ping Test", out target)) return;
                TxtTerminalOutput.Text += "[TOOL] Uruchamianie ping dla " + target + "...\n";
                await RunSshCommandAsync("ping -c 4 " + target);
            }
        }

        private async void BtnToolTraceroute_Click(object sender, RoutedEventArgs e)
        {
            string target = ShowDevLabInput("Traceroute Test", "Podaj cel trasowania (IP / domena):");
            if (!string.IsNullOrEmpty(target))
            {
                if (!TryValidateHost(target, "Traceroute Test", out target)) return;
                await RunSshCommandAsync("traceroute " + target);
            }
        }

        private async void BtnToolIperf_Click(object sender, RoutedEventArgs e)
        {
            string serverIp = ShowDevLabInput("iPerf3 Test", "Podaj IP serwera iPerf3 (lub pozostaw puste dla wersji):", "");
            if (!string.IsNullOrWhiteSpace(serverIp) && !TryValidateHost(serverIp, "iPerf3 Test", out serverIp)) return;
            string cmd = string.IsNullOrWhiteSpace(serverIp) ? "iperf3 -v" : "iperf3 -c " + serverIp;
            await RunSshCommandAsync(cmd);
        }

        private async void BtnToolDiskIo_Click(object sender, RoutedEventArgs e)
        {
            string size = ShowDevLabInput("Disk Benchmark (fio)", "Rozmiar pliku testowego I/O (np. 64M, 128M):", "64M");
            if (string.IsNullOrWhiteSpace(size)) size = "64M";
            if (!SshInputValidator.IsValidFioSize(size, out size))
            {
                ShowToolInputError("Disk Benchmark (fio)", "Nieprawidłowy rozmiar. Użyj formatu: liczba + K/M/G/T, np. 64M, 512M, 1G.");
                return;
            }
            await RunSshCommandAsync("fio --name=test --ioengine=libaio --rw=randwrite --bs=4k --size=" + size + " --numjobs=1 --time_based --runtime=10 --group_reporting");
        }

        private async void BtnToolHtop_Click(object sender, RoutedEventArgs e)
        {
            await RunSshCommandAsync("top -b -n 1 | head -n 20");
        }

        private async void BtnToolMultiPing_Click(object sender, RoutedEventArgs e)
        {
            string target = ShowDevLabInput("Multi-Ping Test", "Podaj adres IP lub domenę:");
            if (string.IsNullOrWhiteSpace(target)) return;

            TxtNetworkScanOutput.Text = "[MULTI-PING] Testowanie " + target + "...\n\n";
            await Task.Run(() =>
            {
                using (Ping ping = new Ping())
                {
                    for (int i = 1; i <= 10; i++)
                    {
                        try
                        {
                            var pingSw = Stopwatch.StartNew();
                            var reply = ping.Send(target, 1000);
                            pingSw.Stop();
                            Dispatcher.Invoke(() =>
                            {
                                if (reply.Status == IPStatus.Success)
                                {
                                    long rtt = reply.RoundtripTime > 0 ? reply.RoundtripTime : pingSw.ElapsedMilliseconds;
                                    string rttText = rtt == 0 ? "<1 ms" : $"{rtt} ms";
                                    TxtNetworkScanOutput.Text += $"[SEQ {i}] Odpowiedź: czas={rttText}\n";
                                }
                                else
                                    TxtNetworkScanOutput.Text += $"[SEQ {i}] {reply.Status}\n";
                                TxtNetworkScanOutput.ScrollToEnd();
                            });
                        }
                        catch { }
                        Thread.Sleep(200);
                    }
                }
            });
        }

        private async void BtnToolTcpPortScan_Click(object sender, RoutedEventArgs e)
        {
            string targetIp = ShowDevLabInput("Skaner Portów TCP", "Podaj adres IP hosta:");
            if (string.IsNullOrWhiteSpace(targetIp)) return;

            TxtNetworkScanOutput.Text = "[TCP SCAN] Skanowanie portów na " + targetIp + "...\n\n";
            int[] commonPorts = { 21, 22, 80, 443, 3389, 8006 };

            await Task.Run(() =>
            {
                foreach (int port in commonPorts)
                {
                    try
                    {
                        using (TcpClient tcp = new TcpClient())
                        {
                            var ar = tcp.BeginConnect(targetIp, port, null, null);
                            if (ar.AsyncWaitHandle.WaitOne(150) && tcp.Connected)
                            {
                                Dispatcher.Invoke(() => TxtNetworkScanOutput.Text += "[OTWARTY] Port " + port + "\n");
                            }
                        }
                    }
                    catch { }
                }
            });
        }

        private async void BtnToolDnsLookup_Click(object sender, RoutedEventArgs e)
        {
            string domain = ShowDevLabInput("DNS Lookup", "Podaj domenę:", "devlabstudy.ovh");
            if (string.IsNullOrWhiteSpace(domain)) return;

            TxtNetworkScanOutput.Text = "[DNS] Sprawdzanie " + domain + "...\n\n";
            await Task.Run(() =>
            {
                try
                {
                    var entry = Dns.GetHostEntry(domain);
                    Dispatcher.Invoke(() =>
                    {
                        foreach (var ip in entry.AddressList)
                        {
                            TxtNetworkScanOutput.Text += "IP: " + ip + "\n";
                        }
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => TxtNetworkScanOutput.Text += "Błąd DNS: " + ex.Message + "\n");
                }
            });
        }

        private void BtnClearToolOutput_Click(object sender, RoutedEventArgs e) => TxtNetworkScanOutput.Text = "Wyczyszczono.\n";
    }
}