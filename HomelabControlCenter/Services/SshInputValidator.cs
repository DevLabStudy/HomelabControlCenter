using System.Net;
using System.Text.RegularExpressions;

namespace HomelabControlCenter.Services;

/// <summary>
/// Ścisła walidacja danych wpisywanych przez użytkownika, które trafiają do komend SSH.
/// Zapobiega wstrzykiwaniu komend (np. "1.1.1.1; rm -rf /").
/// </summary>
public static partial class SshInputValidator
{
    // Nazwa hosta wg RFC 1123: etykiety 1-63 znaków [A-Za-z0-9-], bez myślnika na początku/końcu.
    [GeneratedRegex(@"^(?=.{1,253}$)([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$")]
    private static partial Regex HostnameRegex();

    // Rozmiar dla fio: liczba + opcjonalny sufiks K/M/G/T (np. 64M, 1G, 512M).
    [GeneratedRegex(@"^[1-9][0-9]{0,5}[KMGT]?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeRegex();

    public static bool IsValidHostOrIp(string? value, out string normalized)
    {
        normalized = (value ?? string.Empty).Trim();
        if (normalized.Length == 0) return false;

        if (IPAddress.TryParse(normalized, out var ip))
        {
            // Odrzuć formy niecanoniczne ("1", "0x7f.1", itp.) – akceptuj tylko pełny zapis IPv4/IPv6.
            return ip.ToString().Equals(normalized, System.StringComparison.OrdinalIgnoreCase)
                   && normalized.IndexOf('%') < 0;
        }

        // Nazwa hosta nie może zaczynać się od '-' (ochrona przed wstrzyknięciem opcji).
        return HostnameRegex().IsMatch(normalized);
    }

    public static bool IsValidFioSize(string? value, out string normalized)
    {
        normalized = (value ?? string.Empty).Trim().ToUpperInvariant();
        return SizeRegex().IsMatch(normalized);
    }
}
