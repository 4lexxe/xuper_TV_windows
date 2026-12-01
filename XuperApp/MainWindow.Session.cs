using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using XuperCore;

namespace XuperApp;

public partial class MainWindow
{
    private const string SessionConflictHelp =
        "El proveedor registró la sesión en otro dispositivo o la sesión venció. La app intenta renovarla sola; si el aviso sigue, cargá un archivo de sesión vigente.";

    private static string SessionPath => Path.Combine(AppContext.BaseDirectory, "session.json");

    private static bool IsSessionConflict(ResultException result) =>
        result.ReturnCode.Equals("aaa100083", StringComparison.OrdinalIgnoreCase);

    /// <summary>aaa100083 = sesión en otro dispositivo; aaa100027/aaa100028 = login inválido/token vencido. Todos se resuelven re-activando.</summary>
    private static bool IsSessionError(ResultException result) =>
        IsSessionConflict(result) || result.ReturnCode.Equals("aaa100028", StringComparison.OrdinalIgnoreCase)
        || result.ReturnCode.Equals("aaa100027", StringComparison.OrdinalIgnoreCase);

    /// <summary>Garantiza un session.json parseable; si falta o está roto, bootstrap automático vía NoFace.</summary>
    private async Task<bool> EnsureSessionAsync(System.Threading.CancellationToken ct)
    {
        try
        {
            ParseSession(File.ReadAllText(SessionPath));
            return true;
        }
        catch { }
        return await TryAutoSessionAsync(ct);
    }

    /// <summary>Bootstrap autónomo: relays NoFace → v8/active → guarda session.json.</summary>
    private async Task<bool> TryAutoSessionAsync(System.Threading.CancellationToken ct)
    {
        try
        {
            SetCatalogStatus("Activando sesión…");
            var domainsPath = Path.Combine(AppContext.BaseDirectory, "domains.json");
            if (!File.Exists(domainsPath))
                File.WriteAllText(domainsPath, JsonSerializer.Serialize(new Dictionary<string, string[]>
                { ["portal"] = new[] { "eajmnp.hcgv1dt8.com", "vgwbm.uwfyobivh.com", "rokbd.ysrkwctjg.com" } }));

            var device = DeviceProfile.Production;
            var portal = new PortalClient(device, new MutableKeyProvider(Codec.EffectiveWireKey()),
                new DomainResolver(domainsPath));
            var overrides = await NoFace.ResolveOverridesAsync(
                new[] { "eajmnp.hcgv1dt8.com", "vgwbm.uwfyobivh.com", "rokbd.ysrkwctjg.com" },
                Path.Combine(AppContext.BaseDirectory, "relays.json"), ct);
            if (overrides.Count > 0) portal.ResolveOverrides = overrides;

            var session = await new Auth(portal).BootstrapAsync(ct: ct);
            WriteTextAtomically(SessionPath,
                JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "autolog.txt"),
                    $"[{DateTime.Now:HH:mm:ss}] bootstrap falló: {ex}\n\n");
            }
            catch { }
            return false;
        }
    }

    private void ReloadSession()
    {
        _catalog = null;
        _cdnLoad = null;
        Session session;
        try
        {
            session = ParseSession(File.ReadAllText(SessionPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new SessionFileException(ex);
        }
        var domainsPath = Path.Combine(AppContext.BaseDirectory, "domains.json");
        if (!File.Exists(domainsPath))
            File.WriteAllText(domainsPath, JsonSerializer.Serialize(new Dictionary<string, string[]>
            { ["portal"] = new[] { "eajmnp.hcgv1dt8.com", "vgwbm.uwfyobivh.com" } }));

        var device = DeviceProfile.Production;
        if (!string.IsNullOrEmpty(session.Sn)) device.Sn = session.Sn;
        if (!string.IsNullOrEmpty(session.PortalCode)) device.PortalCode = session.PortalCode;

        var portal = new PortalClient(device, new MutableKeyProvider(Codec.EffectiveWireKey()), new DomainResolver(domainsPath));
        _catalog = new Catalog(portal, session);
    }

    private static Session ParseSession(string json)
    {
        var session = JsonSerializer.Deserialize<Session>(json);
        if (session == null || string.IsNullOrWhiteSpace(session.UserId) || string.IsNullOrWhiteSpace(session.UserToken))
            throw new InvalidDataException("El archivo no contiene una sesión completa.");
        return session;
    }

    private void ShowSessionProblem(string title, string detail)
    {
        _catalog = null;
        _cdnLoad = null;
        SetCatalogStatus("Sesión requerida");
        SectionSummary.Text = "El catálogo requiere una sesión vigente";
        ShowCatalogState(title, detail, CatalogAction.Reload, showSessionAction: true);
    }

    private async void ImportSession_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingColumns) return;
        var picker = new OpenFileDialog
        {
            Title = "Cargar archivo de sesión",
            Filter = "Archivo de sesión (*.json)|*.json",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;

        try
        {
            var json = File.ReadAllText(picker.FileName);
            ParseSession(json);
            if (!Path.GetFullPath(picker.FileName).Equals(SessionPath, StringComparison.OrdinalIgnoreCase))
                WriteTextAtomically(SessionPath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            ShowSessionProblem("No se pudo cargar el archivo", "Elegí un archivo de sesión válido que puedas abrir desde Windows.");
            return;
        }
        await LoadColumnsAsync();
    }

    private static void WriteTextAtomically(string destination, string text)
    {
        var tempPath = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, text);
            File.Move(tempPath, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private sealed class SessionFileException(Exception inner)
        : Exception("No se pudo cargar la sesión local.", inner);
}
