using System;
using System.IO;
using System.Text.Json;

namespace AudioTray;

public class AppSettings
{
    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AudioTray",
        "settings.json");

    public int WidgetWidth { get; set; } = 220; // 130: Mini, 180: Compacto, 220: Normal, 270: Amplio
    public int WidgetLeftOffset { get; set; } = 14; // Separación en px desde el borde izquierdo
    public bool WidgetAutoHide { get; set; } = false;
    public bool EnableTaskbarWidget { get; set; } = true;
    public bool OpenFlyoutOnHover { get; set; } = true; // Mostrar reproductor flotante al pasar el mouse por encima
    public bool ShowFlyoutOnVolumeChange { get; set; } = true; // Mostrar reproductor flotante al subir o bajar volumen
    public int VolumeFlyoutDurationMs { get; set; } = 2500; // Duración en ms antes de auto-ocultar (ej. 2500ms)
    public double BackdropOpacity { get; set; } = 0.65;
    public int BackdropBlur { get; set; } = 20;
    public HashSet<string> SpotifyLikedTracks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string SpotifyClientId { get; set; } = string.Empty;
    public string SpotifyClientSecret { get; set; } = string.Empty;
    public string SpotifyRefreshToken { get; set; } = string.Empty;
    public bool IsSpotifyConnected => !string.IsNullOrEmpty(SpotifyRefreshToken);

    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    public static event Action? SettingsChanged;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var json = File.ReadAllText(SettingsFile);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings != null)
                {
                    settings.SpotifyLikedTracks ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    return settings;
                }
            }
        }
        catch { }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFile);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFile, json);
            SettingsChanged?.Invoke();
        }
        catch { }
    }
}
