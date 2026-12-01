using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;

namespace XuperApp;

/// <summary>
/// Control parental estilo APK (RestrictedLevels): el contenido +18 queda bloqueado
/// detrás de un PIN local. Persiste en LocalAppData/XuperPC/settings.json (SHA-256).
/// El desbloqueo dura la sesión; la búsqueda global filtra items restricted="1"
/// mientras esté bloqueado.
/// </summary>
public partial class MainWindow
{
    private bool _adultUnlocked;
    private TaskCompletionSource<bool>? _pinResult;

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC", "settings.json");

    private const string DefaultPin = "1234";

    private static string HashPin(string pin) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("xuper-pin:" + pin)));

    private string StoredPinHash()
    {
        try
        {
            if (File.Exists(SettingsPath)
                && JsonNode.Parse(File.ReadAllText(SettingsPath)) is JsonObject root
                && root["parentalPin"]?.GetValue<string>() is { Length: > 0 } hash)
                return hash;
        }
        catch { }
        return HashPin(DefaultPin);
    }

    private bool UsingDefaultPin => !File.Exists(SettingsPath)
        || JsonNode.Parse(File.ReadAllText(SettingsPath)) is not JsonObject root
        || root["parentalPin"] == null;

    private void SavePin(string pin)
    {
        try
        {
            JsonObject root = File.Exists(SettingsPath)
                ? JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject ?? []
                : [];
            root["parentalPin"] = HashPin(pin);
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            WriteTextAtomically(SettingsPath, root.ToJsonString());
        }
        catch { }
    }

    /// <summary>Pide el PIN si hace falta. Devuelve true cuando el acceso adulto queda habilitado.</summary>
    private Task<bool> EnsureAdultAccessAsync()
    {
        if (_adultUnlocked) return Task.FromResult(true);
        if (_pinResult != null) return _pinResult.Task;

        _pinResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PinError.Visibility = Visibility.Collapsed;
        PinBox.Password = "";
        PinNewBox.Password = "";
        PinNewPanel.Visibility = Visibility.Collapsed;
        PinDefaultHint.Visibility = UsingDefaultPin ? Visibility.Visible : Visibility.Collapsed;
        PinOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => PinBox.Focus());
        return _pinResult.Task;
    }

    private void ClosePinOverlay(bool unlocked)
    {
        PinOverlay.Visibility = Visibility.Collapsed;
        var pending = _pinResult;
        _pinResult = null;
        pending?.TrySetResult(unlocked);
    }

    private void PinUnlock_Click(object sender, RoutedEventArgs e)
    {
        var pin = PinBox.Password.Trim();
        if (HashPin(pin) != StoredPinHash())
        {
            PinError.Text = "PIN incorrecto — probá de nuevo.";
            PinError.Visibility = Visibility.Visible;
            PinBox.SelectAll();
            PinBox.Focus();
            return;
        }

        var newPin = PinNewBox.Password.Trim();
        if (PinNewPanel.Visibility == Visibility.Visible && newPin.Length >= 4)
            SavePin(newPin);

        _adultUnlocked = true;
        ClosePinOverlay(unlocked: true);
        // Re-render búsqueda/sugerencias — ahora incluye el catálogo +18.
        if (SearchView.Visibility == Visibility.Visible) RenderSearchResults();
    }

    private void PinCancel_Click(object sender, RoutedEventArgs e) => ClosePinOverlay(unlocked: false);

    private void PinChangeToggle_Click(object sender, RoutedEventArgs e)
    {
        PinNewPanel.Visibility = PinNewPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        if (PinNewPanel.Visibility == Visibility.Visible) PinNewBox.Focus();
    }

    private void PinBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; PinUnlock_Click(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; ClosePinOverlay(unlocked: false); }
    }

    private void PinBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => ClosePinOverlay(unlocked: false);
}
