using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HomelabControlCenter.Services;

namespace HomelabControlCenter;

public partial class ScanResultsWindow : Window
{
    public ObservableCollection<SelectableDiscoveredHost> Items { get; } = new();

    public IReadOnlyList<DiscoveredHost> SelectedHosts =>
        Items.Where(i => i.IsSelected).Select(i => i.Source).ToList();

    public ScanResultsWindow(IReadOnlyList<DiscoveredHost> hosts)
    {
        InitializeComponent();
        foreach (var host in hosts)
            Items.Add(new SelectableDiscoveredHost(host));

        ResultsListBox.ItemsSource = Items;
        TxtHeaderTitle.Text = $"Wykryte urządzenia ({Items.Count})";
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int selected = Items.Count(i => i.IsSelected);
        TxtSelectedCount.Text = $"Zaznaczono: {selected} z {Items.Count}";
        BtnAddSelected.IsEnabled = selected > 0;
        BtnAddSelected.Content = selected > 0 ? $"Dodaj zaznaczone ({selected})" : "Dodaj zaznaczone";
    }

    private void HostCheckChanged(object sender, RoutedEventArgs e) => UpdateSelectionSummary();

    private void RowBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is CheckBox)
            return;
        if (sender is FrameworkElement element && element.DataContext is SelectableDiscoveredHost item)
        {
            item.IsSelected = !item.IsSelected;
            UpdateSelectionSummary();
        }
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items)
            item.IsSelected = true;
        UpdateSelectionSummary();
    }

    private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items)
            item.IsSelected = false;
        UpdateSelectionSummary();
    }

    private void BtnAddSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedHosts.Count == 0)
            return;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

public sealed class SelectableDiscoveredHost : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public SelectableDiscoveredHost(DiscoveredHost source)
    {
        Source = source;
    }

    public DiscoveredHost Source { get; }
    public string IpAddress => Source.IpAddress;
    public string Vendor => Source.Vendor;
    public string DetectedOs => Source.DetectedOs;
    public string OpenPortsSummary => Source.OpenPortsSummary;

    public string DisplayHostname =>
        string.IsNullOrWhiteSpace(Source.Hostname) || Source.Hostname == Source.IpAddress
            ? (string.IsNullOrEmpty(Source.Vendor) ? $"Host {Source.IpAddress}" : $"{Source.Vendor} ({Source.IpAddress})")
            : Source.Hostname;

    public string MacDisplay =>
        string.IsNullOrWhiteSpace(Source.MacAddress) ? "—" : Source.MacAddress;

    public Visibility VendorVisibility =>
        string.IsNullOrWhiteSpace(Source.Vendor) ? Visibility.Collapsed : Visibility.Visible;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
