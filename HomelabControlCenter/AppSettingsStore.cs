using System;
using System.IO;
using System.Text.Json;

namespace HomelabControlCenter
{
    public sealed class AppSettings
    {
        public string OrbitApiUrl { get; set; } = "http://localhost:5001";
        public string CaUrl { get; set; } = string.Empty;
        public string CaPath { get; set; } = string.Empty;
    }

    internal static class AppSettingsStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public static string FilePath
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "HomelabControlCenter", "settings.json");
            }
        }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new AppSettings();
                string json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            catch (IOException)
            {
                return new AppSettings();
            }
            catch (UnauthorizedAccessException)
            {
                return new AppSettings();
            }
            catch (JsonException)
            {
                return new AppSettings();
            }
        }

        public static void Save(AppSettings settings)
        {
            string directory = Path.GetDirectoryName(FilePath)
                ?? throw new InvalidOperationException("Nie można wyznaczyć katalogu ustawień.");
            Directory.CreateDirectory(directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
        }
    }
}
