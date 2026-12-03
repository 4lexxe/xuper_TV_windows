using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LibVLCSharp.Shared;

namespace XuperApp;

/// <summary>
/// Configuración: idioma preferido (audio + subtítulos) y control parental
/// (cambiar PIN / bloquear de nuevo). Persiste en settings.json.
/// </summary>
public partial class MainWindow
{
    private bool _settingsLoading;

    /// <summary>Solo devuelve idioma si el usuario lo eligió en Configuración — si no, no se tocan las pistas.</summary>
    private string? PreferredLanguage()
    {
        try
        {
            if (File.Exists(SettingsPath)
                && JsonNode.Parse(File.ReadAllText(SettingsPath)) is JsonObject root
                && root["preferredLang"]?.GetValue<string>() is { Length: > 0 } lang)
                return lang;
        }
        catch { }
        return null;
    }

    private void SavePreferredLanguage(string lang)
    {
        try
        {
            JsonObject root = File.Exists(SettingsPath)
                ? JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject ?? []
                : [];
            root["preferredLang"] = lang;
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            WriteTextAtomically(SettingsPath, root.ToJsonString());
        }
        catch { }
    }

    private void ConfigureMediaTracks(Media media, string url, IReadOnlyList<(string Lang, string Url)>? subs)
    {
        // VLC elige la pista al abrir el video. Cambiarla automáticamente durante
        // la reproducción puede desincronizar el reloj del MPEG-TS.
        var preferred = PreferredLanguage();
        if (preferred is "en" or "pt")
            media.AddOption($":audio-language={preferred}");

        var transportStream = Uri.TryCreate(url, UriKind.Absolute, out var source) &&
            source.Scheme is ("http" or "https") &&
            source.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        // En algunos streams HEVC el decoder multihilo deja de entregar
        // fotogramas después de saltar a otra parte. La GPU sigue disponible.
        if (transportStream) media.AddOption(":avcodec-threads=1");

        if (subs is not { Count: > 0 }) return;
        var attached = false;
        foreach (var (lang, sub) in subs)
        {
            if (Uri.TryCreate(sub, UriKind.Absolute, out var subtitle) && subtitle.Scheme is "http" or "https")
                attached |= media.AddSlave(MediaSlaveType.Subtitle,
                    lang.StartsWith("es", StringComparison.OrdinalIgnoreCase) ? 2u : 1u, subtitle.AbsoluteUri);
        }

        // El demultiplexor TS de VLC pierde la sincronía con subtítulos externos
        // en estos streams. avformat mantiene el reloj y los fotogramas en marcha.
        if (attached && transportStream) media.AddOption(":demux=avformat");
    }

    // ---- overlay de configuración ----

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        _settingsLoading = true;
        PrefLangBox.SelectedIndex = PreferredLanguage() switch
        {
            "en" => 1,
            "pt" => 2,
            "auto" => 3,
            _ => 0,
        };
        SettingsPinChange.Visibility = Visibility.Collapsed;
        SettingsPinMsg.Visibility = Visibility.Collapsed;
        AdultStateText.Text = _adultUnlocked
            ? "Contenido +18: desbloqueado en esta sesión"
            : "Contenido +18: bloqueado (PIN requerido)";
        _settingsLoading = false;
        SettingsOverlay.Visibility = Visibility.Visible;
    }

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e) =>
        SettingsOverlay.Visibility = Visibility.Collapsed;

    private void SettingsClose_Click(object sender, RoutedEventArgs e) =>
        SettingsOverlay.Visibility = Visibility.Collapsed;

    private void PrefLang_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoading) return;
        SavePreferredLanguage(PrefLangBox.SelectedIndex switch
        {
            1 => "en",
            2 => "pt",
            3 => "auto",
            _ => "es",
        });
    }

    private void LockAdult_Click(object sender, RoutedEventArgs e)
    {
        _adultUnlocked = false;
        AdultStateText.Text = "Contenido +18: bloqueado (PIN requerido)";
        if (SearchView.Visibility == Visibility.Visible) RenderSearchResults();
    }

    private void SettingsPinToggle_Click(object sender, RoutedEventArgs e)
    {
        SettingsPinChange.Visibility = SettingsPinChange.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        if (SettingsPinChange.Visibility == Visibility.Visible) SettingsPinBox.Focus();
    }

    private void SettingsPinSave_Click(object sender, RoutedEventArgs e)
    {
        var pin = SettingsPinBox.Password.Trim();
        if (pin.Length < 4 || !pin.All(char.IsDigit))
        {
            SettingsPinMsg.Text = "Mínimo 4 dígitos.";
            SettingsPinMsg.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        else
        {
            SavePin(pin);
            SettingsPinBox.Password = "";
            SettingsPinMsg.Text = "PIN guardado.";
            SettingsPinMsg.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        }
        SettingsPinMsg.Visibility = Visibility.Visible;
    }

    private void ExportSession_Click(object sender, RoutedEventArgs e)
    {
        SessionMsg.Visibility = Visibility.Collapsed;
        try
        {
            if (!File.Exists(SessionPath))
            {
                SessionMsg.Text = "No hay sesión activa para exportar.";
                SessionMsg.Foreground = System.Windows.Media.Brushes.Salmon;
                SessionMsg.Visibility = Visibility.Visible;
                return;
            }
            var picker = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Exportar sesión",
                Filter = "Archivo de sesión (*.json)|*.json",
                FileName = "xuper-session.json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (picker.ShowDialog(this) != true) return;
            File.Copy(SessionPath, picker.FileName, overwrite: true);
            SessionMsg.Text = $"Sesión exportada a {picker.FileName}";
            SessionMsg.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
            SessionMsg.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            SessionMsg.Text = $"No se pudo exportar: {ex.Message}";
            SessionMsg.Foreground = System.Windows.Media.Brushes.Salmon;
            SessionMsg.Visibility = Visibility.Visible;
        }
    }

    private async void ReactivateSession_Click(object sender, RoutedEventArgs e)
    {
        SessionMsg.Visibility = Visibility.Collapsed;
        if (await TryAutoSessionAsync(_lifetime.Token))
        {
            SessionMsg.Text = "Sesión reactivada.";
            SessionMsg.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        }
        else
        {
            SessionMsg.Text = $"No se pudo reactivar: {_lastSessionError}";
            SessionMsg.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        SessionMsg.Visibility = Visibility.Visible;
    }
}
