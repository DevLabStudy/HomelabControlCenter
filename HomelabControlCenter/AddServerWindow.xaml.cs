using System;
using System.Windows;
using System.Windows.Media;
using HomelabControlCenter.Services;

namespace HomelabControlCenter
{
    public partial class AddServerWindow : Window
    {
        private readonly bool _isEditMode;

        public string ServerName => TxtServerName.Text.Trim();
        public string ServerIp => TxtServerIp.Text.Trim();
        public string ServerUser => TxtServerUser.Text.Trim();
        public string ServerPassword => TxtServerPassword.Password;
        public string ServerMac => MacAddressService.Normalize(TxtServerMac.Text);
        public bool RememberPassword => ChkRememberPassword.IsChecked == true;
        public bool KeepExistingPassword => _isEditMode && string.IsNullOrEmpty(TxtServerPassword.Password) && RememberPassword;

        public AddServerWindow(ServerNode? existing = null)
        {
            InitializeComponent();
            _isEditMode = existing != null;

            if (existing != null)
            {
                Title = "Edytuj Serwer";
                TxtWindowTitle.Text = "Edytuj Serwer";
                BtnSave.Content = "Zapisz zmiany";
                TxtPasswordLabel.Text = "Hasło SSH (zostaw puste, aby zachować obecne):";

                TxtServerName.Text = existing.Name;
                TxtServerIp.Text = existing.IpAddress;
                TxtServerUser.Text = existing.Username;
                TxtServerMac.Text = existing.MacAddress;
                ChkRememberPassword.IsChecked = existing.RememberPassword;
            }
        }

        private async void BtnLookupMac_Click(object sender, RoutedEventArgs e)
        {
            string target = TxtServerIp.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                SetMacStatus("Najpierw wpisz adres IP lub nazwę hosta.", Brushes.Orange);
                return;
            }

            BtnLookupMac.IsEnabled = false;
            SetMacStatus("Szukam adresu MAC w tablicy ARP...", Brushes.LightSkyBlue);
            try
            {
                string? found = await MacAddressService.TryLookupMacFromArpAsync(target);
                if (!string.IsNullOrEmpty(found))
                {
                    TxtServerMac.Text = found;
                    SetMacStatus($"Znaleziono adres MAC: {found}", Brushes.LightGreen);
                }
                else
                {
                    SetMacStatus("Nie znaleziono MAC w tablicy ARP. Możesz wpisać go ręcznie.", Brushes.Orange);
                }
            }
            catch (Exception ex)
            {
                SetMacStatus($"Błąd odczytu tablicy ARP: {ex.Message}", Brushes.IndianRed);
            }
            finally
            {
                BtnLookupMac.IsEnabled = true;
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(ServerName) || string.IsNullOrWhiteSpace(ServerIp) || string.IsNullOrWhiteSpace(ServerUser))
            {
                MessageBox.Show("Uzupełnij nazwę, adres IP oraz użytkownika SSH.", "Błąd walidacji", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string rawMac = TxtServerMac.Text.Trim();
            if (!MacAddressService.IsValidOrEmpty(rawMac))
            {
                SetMacStatus("Nieprawidłowy format MAC. Użyj XX:XX:XX:XX:XX:XX lub XX-XX-XX-XX-XX-XX (bez mieszania separatorów).", Brushes.IndianRed);
                MessageBox.Show(
                    "Nieprawidłowy format adresu MAC.\nUżyj formatu XX:XX:XX:XX:XX:XX lub XX-XX-XX-XX-XX-XX bez mieszania separatorów.",
                    "Błąd walidacji",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void SetMacStatus(string message, Brush color)
        {
            TxtMacStatus.Text = message;
            TxtMacStatus.Foreground = color;
        }
    }
}
