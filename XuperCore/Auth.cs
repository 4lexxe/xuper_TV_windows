using System.Text.Json.Nodes;

namespace XuperCore;

/// <summary>Estado de sesión persistente (session.json).</summary>
public sealed class Session
{
    public string Sn { get; set; } = "";
    public string SnToken { get; set; } = "";
    public string UserId { get; set; } = "";
    public string UserToken { get; set; } = "";
    public string JwtToken { get; set; } = "";
    public string PortalCode { get; set; } = "masnew";
    public string HasPay { get; set; } = "0";
    public string UserIdentity { get; set; } = "1";
    public string ActiveTime { get; set; } = "";
}

/// <summary>
/// Fingerprint de dispositivo para SnTokenBean — defaults = el capturado del
/// dispositivo de producción (OPPO PJH110), válido en servidor.
/// </summary>
public sealed class DeviceFingerprint
{
    public string AndroidId { get; init; } = "ad9e676208995227";
    public string Board { get; init; } = "PJH110";
    public string Brand { get; init; } = "OPPO";
    public string CpuAbi { get; init; } = "arm64-v8a";
    public string CpuId { get; init; } = "";
    public string Device { get; init; } = "star2qltechn";
    public string DiskInfo { get; init; } = "";
    public string Display { get; init; } = "UQ1A.240205.11101510 release-keys";
    public string EtheMac { get; init; } = "02:00:00:00:00:00";
    public string Fingerprint { get; init; } = "samsung/star2qltezh/star2qltechn:14/UQ1A.240205.11101510/ucsm.20261110.151005:user/release-keys";
    public string GatewayMac { get; init; } = "02:00:00:00:00:00";
    public string Hardware { get; init; } = "qcom";
    public string Host { get; init; } = "UBNX";
    public string Manufacturer { get; init; } = "OPPO";
    public string RamSize { get; init; } = "6,23 GB";
    public string RomSize { get; init; } = "24,75 GB";
    public string SerialNumber { get; set; } = Guid.NewGuid().ToString("N");
    public string Tags { get; init; } = "release-keys";
    public string VerId { get; init; } = "UQ1A.240205.11101510";
    public string WifiMac { get; init; } = "00:db:6b:6d:69:5f";
}

/// <summary>
/// Flujo de auth real capturado (no hay login clásico — el servicio
/// auto-provisiona cuentas trial):
///   1. v3/snToken  — fingerprint; sn/deviceToken vacíos en dispositivo nuevo
///   2. v8/active   — snToken + sn fabricado → userId, userToken, jwtToken
/// OJO: v8/active está geo-bloqueado para algunas IPs residenciales
/// (portal100024). El resto de endpoints funcionan sin restricción.
/// </summary>
public sealed class Auth
{
    private readonly PortalClient _portal;

    public Auth(PortalClient portal) => _portal = portal;

    public async Task<Session> SnTokenAsync(DeviceFingerprint fp, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["androidId"] = fp.AndroidId,
            ["board"] = fp.Board,
            ["brand"] = fp.Brand,
            ["cpuAbi"] = fp.CpuAbi,
            ["cpuId"] = fp.CpuId,
            ["device"] = fp.Device,
            ["diskInfo"] = fp.DiskInfo,
            ["display"] = fp.Display,
            ["etheMac"] = fp.EtheMac,
            ["fingerprint"] = fp.Fingerprint,
            ["gatewayMac"] = fp.GatewayMac,
            ["hardware"] = fp.Hardware,
            ["host"] = fp.Host,
            ["manufacturer"] = fp.Manufacturer,
            ["ramSize"] = fp.RamSize,
            ["romSize"] = fp.RomSize,
            ["serialNumber"] = fp.SerialNumber,
            ["tags"] = fp.Tags,
            ["verId"] = fp.VerId,
            ["wifiMac"] = fp.WifiMac,
        };
        var resp = await _portal.PostAsync("portal", "/api/portalCore/v3/snToken", body, ct: ct);
        var data = resp["data"] as JsonObject ?? resp;
        return new Session
        {
            Sn = data?["sn"]?.GetValue<string>() ?? "",
            SnToken = data?["snToken"]?.GetValue<string>() ?? "",
            UserId = data?["userId"]?.ToString() ?? "",
        };
    }

    /// <summary>v8/active — activa el dispositivo y devuelve la sesión completa.</summary>
    public async Task<Session> ActiveAsync(Session session, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["authCode"] = "",
            ["authVersion"] = "",
            ["channel"] = "default",
            ["macAddr"] = "02:00:00:00:00:00",
            ["matadata"] = "",
            ["openNum"] = 0,
            ["reserve1"] = _portal.Device.Reserve1,
            ["signdata"] = "",
            // snToken emitido por v3/snToken para ESTE sn — vacío solo funciona
            // si el sn ya fue provisionado antes; para sns nuevos es requerido
            ["snToken"] = session.SnToken,
        };
        var resp = await _portal.PostAsync("portal", "/api/portalCore/v8/active", body, ct: ct);
        var data = resp["data"] as JsonObject ?? resp;
        session.UserId = data?["userId"]?.ToString() ?? session.UserId;
        session.UserToken = data?["userToken"]?.GetValue<string>() ?? "";
        session.JwtToken = data?["jwtToken"]?.GetValue<string>() ?? "";
        session.HasPay = data?["hasPay"]?.ToString() ?? "0";
        session.UserIdentity = data?["userIdentity"]?.ToString() ?? "1";
        session.ActiveTime = data?["activeTime"]?.GetValue<string>() ?? "";
        return session;
    }

    /// <summary>
    /// Un intento de bootstrap: snToken (directo — no geo-bloqueado) → v8/active
    /// (opcionalmente vía proxy http/socks5 — es el único paso geo-bloqueado,
    /// portal100024). El body viaja cifrado 3DES por TLS end-to-end: el proxy
    /// solo transporta, no puede leerlo ni modificarlo.
    /// </summary>
    public async Task<Session> BootstrapOnceAsync(DeviceFingerprint fp, string? proxy, CancellationToken ct)
    {
        var savedTok = _portal.Device.DeviceToken;
        var savedSn = _portal.Device.Sn;
        try
        {
            // sn guardado (si hay) identifica el device en snToken — como la app real.
            var session = await SnTokenAsync(fp, ct);
            // si el server no devuelve sn: device conocido → conservar el sn
            // guardado; device nuevo → DERIVAR del snToken (ac/a1.java):
            // md5(snToken + salt) — el server lo recalcula en v8/active
            // (portal100059 si no coincide)
            if (string.IsNullOrEmpty(session.Sn))
                session.Sn = !string.IsNullOrEmpty(_portal.Device.Sn)
                    ? _portal.Device.Sn
                    : Trace.Md5Hex(session.SnToken + "ntFT65w6itH!lHCPw7D=@qnsFC5adD28");
            _portal.Device.Sn = session.Sn;
            if (proxy?.StartsWith("relay+", StringComparison.OrdinalIgnoreCase) == true)
            {
                // relay+URL = endpoint propio que reenvía la request al portal
                // (p. ej. Cloudflare Worker) — no es un CONNECT-proxy
                _portal.UrlOverride = proxy[6..];
                try { return await ActiveAsync(session, ct); }
                finally { _portal.UrlOverride = null; }
            }
            _portal.Proxy = proxy;
            try { return await ActiveAsync(session, ct); }
            finally { _portal.Proxy = null; }
        }
        finally
        {
            if (string.IsNullOrEmpty(_portal.Device.Sn)) _portal.Device.Sn = savedSn;
            _portal.Device.DeviceToken = savedTok;
        }
    }

    /// <summary>
    /// Bootstrap completo: snToken → active. sn fabricado tipo pm-clear.
    /// proxy: solo se usa para v8/active (geo-block); snToken va directo.
    /// </summary>
    public Task<Session> BootstrapAsync(DeviceFingerprint? fp = null, CancellationToken ct = default, string? proxy = null)
        => BootstrapOnceAsync(fp ?? new DeviceFingerprint(), proxy, ct);

    public static string Md5Hex(string input) => Trace.Md5Hex(input);
}
