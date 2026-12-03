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

    private string? _lastSessionError;

    /// <summary>Bootstrap autónomo: relays NoFace → v8/active → guarda session.json.
    /// Reintenta x3 con pausa — redes lentas, DoH caído o resolución tardía.</summary>
    private async Task<bool> TryAutoSessionAsync(System.Threading.CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                SetCatalogStatus(attempt == 1 ? "Activando sesión…" : $"Activando sesión… (intento {attempt}/3)");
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

                var session = await BootstrapWithFallbackAsync(portal, domainsPath, ct);
                WriteTextAtomically(SessionPath,
                    JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true }));
                _lastSessionError = null;
                return true;
            }
            catch (Exception ex)
            {
                _lastSessionError = ex.Message;
                try
                {
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "autolog.txt"),
                        $"[{DateTime.Now:HH:mm:ss}] bootstrap intento {attempt} falló: {ex}\n\n");
                }
                catch { }
                if (attempt < 3)
                    try { await Task.Delay(4000, ct); } catch (OperationCanceledException) { break; }
            }
        }
        return false;
    }

    /// <summary>
    /// Bootstrap normal; si v8/active responde portal100024 (región bloqueada),
    /// reintenta la activación a través de proxies: primero los configurados en
    /// domains.json ("activate_proxy": ["http://…", "socks5://…"]), después una
    /// lista pública de proxies HTTPS. El body va cifrado por TLS — el proxy
    /// solo túnel. Cada intento pide un snToken nuevo (es de un solo uso).
    /// </summary>
    private async Task<Session> BootstrapWithFallbackAsync(
        PortalClient portal, string domainsPath, System.Threading.CancellationToken ct)
    {
        var auth = new Auth(portal);
        var fp = LoadDeviceFingerprint();
        try
        {
            return await auth.BootstrapOnceAsync(fp, null, ct);
        }
        catch (ResultException rex) when (!rex.ReturnCode.Equals("portal100024", StringComparison.OrdinalIgnoreCase))
        {
            throw;
        }
        catch (ResultException geo)
        {
            LogAuto($"v8/active geo-bloqueado ({geo.ReturnCode}) — probando proxies de activación");
        }

        var proxies = ConfiguredProxies(domainsPath);
        proxies.AddRange(await FetchPublicProxiesAsync(ct));
        proxies = proxies.Distinct().ToList();
        Exception? lastProxyError = null;
        portal.MaxTimeSeconds = 14; // proxies públicos mueren lento — timeouts cortos
        try
        {
            foreach (var proxy in proxies.Take(30))
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    SetCatalogStatus("Activando sesión… (vía proxy)");
                    var session = await auth.BootstrapOnceAsync(fp, proxy, ct);
                    LogAuto($"activación OK vía proxy {proxy}");
                    SaveWorkingProxy(proxy);
                    return session;
                }
                catch (Exception ex)
                {
                    lastProxyError = ex;
                    LogAuto($"proxy {proxy} falló: {ex.Message}");
                }
            }
        }
        finally { portal.MaxTimeSeconds = 20; }
        throw new ResultException("portal100024",
            $"activación bloqueada por región y los proxies fallaron ({lastProxyError?.Message ?? "sin proxies disponibles"})");
    }

    /// <summary>
    /// Proxies de activación, en orden de prioridad: los que ya funcionaron antes
    /// (activate_proxy.json), después los configurados a mano en domains.json
    /// ("activate_proxy": ["http://…", "socks5://…"]).
    /// </summary>
    private static List<string> ConfiguredProxies(string domainsPath)
    {
        var list = new List<string>();
        try
        {
            var cached = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "activate_proxy.json")).Trim();
            if (cached.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                || cached.StartsWith("socks", StringComparison.OrdinalIgnoreCase))
                list.Add(cached);
        }
        catch { }
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(domainsPath)) as System.Text.Json.Nodes.JsonObject;
            if (node?["activate_proxy"] is System.Text.Json.Nodes.JsonArray arr)
                foreach (var v in arr)
                {
                    var s = v?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
        }
        catch { }
        return list;
    }

    private static void SaveWorkingProxy(string proxy)
    {
        try
        {
            WriteTextAtomically(Path.Combine(AppContext.BaseDirectory, "activate_proxy.json"), proxy);
        }
        catch { }
    }

    /// <summary>
    /// Listas públicas de proxies (GitHub, actualizadas por hora). Solo se usan
    /// para v8/active: TLS end-to-end — el proxy no ve el contenido. Incluye
    /// HTTP y SOCKS5 (las listas SOCKS suelen estar más sanas).
    /// </summary>
    private static async Task<List<string>> FetchPublicProxiesAsync(System.Threading.CancellationToken ct)
    {
        var sources = new[]
        {
            ("https://raw.githubusercontent.com/TheSpeedX/PROXY-List/master/socks5.txt", "socks5"),
            ("https://raw.githubusercontent.com/TheSpeedX/PROXY-List/master/http.txt", "http"),
            ("https://raw.githubusercontent.com/proxifly/free-proxy-list/main/proxies/protocols/socks5/data.txt", "socks5"),
            ("https://raw.githubusercontent.com/proxifly/free-proxy-list/main/proxies/protocols/http/data.txt", "http"),
        };
        var proxies = new List<string>();
        foreach (var (url, scheme) in sources)
        {
            try
            {
                var body = await CurlTransport.GetAsync(url, ct: ct);
                foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var l = line.Trim();
                    if (System.Text.RegularExpressions.Regex.IsMatch(l, @"^\d{1,3}(\.\d{1,3}){3}:\d{2,5}$"))
                        proxies.Add($"{scheme}://{l}");
                }
            }
            catch { }
        }
        var rnd = new Random();
        return proxies.OrderBy(_ => rnd.Next()).ToList();
    }

    private static void LogAuto(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "autolog.txt"),
                $"[{DateTime.Now:HH:mm:ss}] {msg}\n");
        }
        catch { }
    }

    /// <summary>
    /// Identidad estable por instalación (device.json): androidId y serialNumber
    /// únicos por PC — como en Android real, donde cada dispositivo tiene el
    /// suyo. Compartir un androidId fijo entre todas las instalaciones puede
    /// provocar conflictos de sesión (aaa100083) o throttling del portal.
    /// </summary>
    private static DeviceFingerprint LoadDeviceFingerprint()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "device.json");
        try
        {
            var node = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (node != null
                && node.TryGetValue("androidId", out var aid) && aid?.Length == 16
                && node.TryGetValue("serialNumber", out var serial) && !string.IsNullOrEmpty(serial))
                return new DeviceFingerprint { AndroidId = aid, SerialNumber = serial };
        }
        catch { }

        var fp = new DeviceFingerprint
        {
            AndroidId = Guid.NewGuid().ToString("N")[..16],
            SerialNumber = Guid.NewGuid().ToString("N"),
        };
        try
        {
            WriteTextAtomically(path, JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["androidId"] = fp.AndroidId,
                ["serialNumber"] = fp.SerialNumber,
            }));
        }
        catch { }
        return fp;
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
        if (!string.IsNullOrEmpty(_lastSessionError))
            detail = $"{detail}\nÚltimo error: {_lastSessionError}";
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
