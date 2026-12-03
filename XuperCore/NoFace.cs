using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XuperCore;

/// <summary>
/// Réplica del "VPN" NoFace del APK: en realidad es un resolvedor DoH privado
/// (ControlD) que devuelve IPs relay para los dominios del portal. Conectando
/// TLS a esas IPs con SNI=dominio real, el portal ve la IP del relay (US) y
/// se salta el geo-block de v8/active (portal100024).
///
/// Flujo replicado de nf.D/At/G (libnfbrand.so):
///   1. GET https://nofacetv-codes.anonymoussa95666.workers.dev/dns
///      ?nonce&ts&att=HMAC-SHA256(secret, nonce|ts|cert)&v&id  → "host|ip|path,..."
///   2. DoH RFC8484: GET https://{ip}/{path}?dns={b64} SNI=host → A records (relays)
/// </summary>
public static class NoFace
{
    private const string WorkerBase = "https://nofacetv-codes.anonymoussa95666.workers.dev";
    private const string CertHex = "366fa8f1a4e4e9037bbda4b21b3bec9b6112eff96bfdc53dc4b49207f3f2cbac";
    // secret HMAC: XOR de los arrays del fallback SDK<21 de WorkerKey.java
    private static readonly byte[] Secret = Convert.FromHexString(
        "7a5c0a4b12bbd3f090116739b250e2c683c7168dea86232df577333c7cb65bae");

    private sealed record DohConfig(string Host, string Ip, string[] Paths);

    private static string AttUrl(string path)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var att = Convert.ToHexString(
            new HMACSHA256(Secret).ComputeHash(Encoding.UTF8.GetBytes($"{nonce}|{ts}|{CertHex}")))
            .ToLowerInvariant();
        return $"{WorkerBase}{path}?nonce={nonce}&ts={ts}&att={att}&v=49920&id=ad9e676208995227";
    }

    /// <summary>Descarga la config DoH ("host|ip|path1,path2"). Null si falla.</summary>
    private static async Task<DohConfig?> FetchConfigAsync(CancellationToken ct)
    {
        try
        {
            // curl.exe: Schannel/.NET queda bloqueado por el fingerprint TLS de CF Workers
            var psi = new System.Diagnostics.ProcessStartInfo("curl.exe",
                $"-s --max-time 10 \"{AttUrl("/dns")}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var body = (await proc.StandardOutput.ReadToEndAsync(ct)).Trim();
            var parts = body.Split('|');
            if (parts.Length < 3) return null;
            var paths = parts[2].Trim().Split(',', StringSplitOptions.RemoveEmptyEntries);
            return paths.Length == 0 ? null : new DohConfig(parts[0].Trim(), parts[1].Trim(), paths);
        }
        catch { return null; }
    }

    private static byte[] BuildDnsQuery(string domain)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 18, 52, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (var lbl in domain.Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(lbl);
            if (b.Length == 0) continue;
            ms.WriteByte((byte)(b.Length & 63));
            ms.Write(b);
        }
        ms.Write(new byte[] { 0, 0, 1, 0, 1 });
        return ms.ToArray();
    }

    private static List<string> ParseDnsResponse(byte[] body)
    {
        var ips = new List<string>();
        if (body.Length < 12) return ips;
        int an = (body[6] << 8) | body[7], off = 12;
        while (off < body.Length && body[off] != 0) off += 1 + body[off];
        off += 5;
        for (int i = 0; i < an && off + 10 <= body.Length; i++)
        {
            if ((body[off] & 0xC0) == 0xC0) off += 2;
            else { while (off < body.Length && body[off] != 0) off += 1 + body[off]; off++; }
            int rdlen = (body[off + 8] << 8) | body[off + 9];
            int rtype = (body[off] << 8) | body[off + 1];
            off += 10;
            if (rtype == 1 && rdlen == 4 && off + 4 <= body.Length)
            {
                var ip = $"{body[off]}.{body[off + 1]}.{body[off + 2]}.{body[off + 3]}";
                if (ip != "0.0.0.0") ips.Add(ip); // 0.0.0.0 = dominio bloqueado por el perfil ControlD
            }
            off += rdlen;
        }
        return ips;
    }

    /// <summary>DoH query igual que D.queryIP: TLS a ip:443 con SNI=host.</summary>
    private static async Task<List<string>> DohQueryAsync(DohConfig cfg, string domain, CancellationToken ct)
    {
        var b64 = Convert.ToBase64String(BuildDnsQuery(domain))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        foreach (var path in cfg.Paths)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(cfg.Ip, 443, ct);
                using var ssl = new SslStream(tcp.GetStream(), false, (a, b, c, d) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                { TargetHost = cfg.Host }, ct);
                var req = Encoding.ASCII.GetBytes(
                    $"GET {path}?dns={b64} HTTP/1.1\r\nHost: {cfg.Host}\r\n" +
                    "accept: application/dns-message\r\nConnection: close\r\n\r\n");
                await ssl.WriteAsync(req, ct);
                using var ms = new MemoryStream();
                var buf = new byte[8192];
                int n;
                while ((n = await ssl.ReadAsync(buf, ct)) > 0) ms.Write(buf, 0, n);
                var resp = ms.ToArray();
                var sep = Array.FindIndex(Enumerable.Range(0, Math.Max(0, resp.Length - 3)).ToArray(),
                    i => resp[i] == 13 && resp[i + 1] == 10 && resp[i + 2] == 13 && resp[i + 3] == 10);
                var body = sep >= 0 ? resp[(sep + 4)..] : resp;
                var ips = ParseDnsResponse(body);
                if (ips.Count > 0) return ips;
            }
            catch { }
        }
        return new List<string>();
    }

    /// <summary>
    /// DoH público JSON (dns.google / cloudflare-dns) — fallback cuando el DoH
    /// privado no devuelve IPs para un dominio (red que bloquea workers.dev,
    /// perfil ControlD baneando la IP origen, etc.). Devuelve las IPs reales
    /// del dominio: no saltan geo-block como los relays, pero rescatan al
    /// usuario de DNS envenenado/caído del resolver local.
    /// </summary>
    private static async Task<List<string>> PublicDohAsync(string domain, CancellationToken ct)
    {
        var urls = new[]
        {
            ($"https://dns.google/resolve?name={domain}&type=A", false),
            ($"https://cloudflare-dns.com/dns-query?name={domain}&type=A", true),
        };
        foreach (var (url, needsAccept) in urls)
        {
            try
            {
                var headers = needsAccept
                    ? new Dictionary<string, string> { ["accept"] = "application/dns-json" }
                    : null;
                var body = await CurlTransport.GetAsync(url, headers, ct);
                var answers = JsonNode.Parse(body)?["Answer"] as JsonArray;
                var ips = new List<string>();
                if (answers != null)
                    foreach (var ans in answers)
                    {
                        if (ans?["type"]?.GetValue<int>() != 1) continue;
                        var data = ans["data"]?.GetValue<string>();
                        if (data != null && IPAddress.TryParse(data, out var ip) && ip.ToString() != "0.0.0.0")
                            ips.Add(ip.ToString());
                    }
                if (ips.Count > 0) return ips;
            }
            catch { }
        }
        return new List<string>();
    }

    /// <summary>
    /// Resuelve dominios a IPs relay via el DoH NoFace, con cache persistente:
    /// el perfil ControlD puede bloquear por IP origen (devuelve 0.0.0.0), pero
    /// los relays siguen sirviendo — si el DoH no da IPs se usa el último mapa
    /// conocido (relays.json). Si tampoco hay cache, DoH público como último
    /// recurso (IPs reales — evita DNS envenenado, no evita geo-block).
    /// </summary>
    public static async Task<List<string>> ResolveOverridesAsync(
        IEnumerable<string> domains, string? cachePath = null, CancellationToken ct = default)
    {
        var cached = cachePath != null ? LoadCache(cachePath) : new();
        var fresh = new Dictionary<string, List<string>>();
        var cfg = await FetchConfigAsync(ct);
        var domainList = domains.ToList();
        if (cfg != null)
            foreach (var d in domainList)
            {
                var ips = await DohQueryAsync(cfg, d, ct);
                if (ips.Count > 0) fresh[d] = ips;
            }

        // último recurso para dominios sin relay ni cache: IPs reales por DoH público
        foreach (var d in domainList)
            if (!fresh.ContainsKey(d) && !cached.ContainsKey(d))
            {
                var ips = await PublicDohAsync(d, ct);
                if (ips.Count > 0) fresh[d] = ips;
            }

        if (fresh.Count > 0 && cachePath != null) SaveCache(cachePath, fresh);

        var overrides = new List<string>();
        foreach (var d in domainList)
        {
            var ips = fresh.TryGetValue(d, out var f) ? f
                : cached.TryGetValue(d, out var c) ? c : null;
            if (ips != null)
                foreach (var ip in ips)
                    overrides.Add($"{d}:443:{ip}");
        }
        return overrides;
    }

    private static Dictionary<string, List<string>> LoadCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject;
            var map = new Dictionary<string, List<string>>();
            if (node == null) return map;
            foreach (var kv in node)
                if (kv.Value is System.Text.Json.Nodes.JsonArray arr)
                    map[kv.Key] = arr.OfType<System.Text.Json.Nodes.JsonValue>()
                        .Select(v => v.GetValue<string>()).Where(s => s != "0.0.0.0").ToList();
            return map;
        }
        catch { return new(); }
    }

    private static void SaveCache(string path, Dictionary<string, List<string>> map)
    {
        try
        {
            var obj = new System.Text.Json.Nodes.JsonObject();
            foreach (var kv in map)
                obj[kv.Key] = new System.Text.Json.Nodes.JsonArray(
                    kv.Value.Select(ip => System.Text.Json.Nodes.JsonValue.Create(ip)).ToArray());
            File.WriteAllText(path, obj.ToJsonString());
        }
        catch { }
    }
}
