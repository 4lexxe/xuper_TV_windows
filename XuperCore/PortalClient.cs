using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XuperCore;

public sealed class ResultException : Exception
{
    public string ReturnCode { get; }
    public ResultException(string returnCode, string? message)
        : base($"[{returnCode}] {message}") => ReturnCode = returnCode;
}

/// <summary>
/// Cliente del portal validado contra producción:
///   POST https://{host}{path}   body = hex(b64(3DES(json+comunes))), content-type text/plain
///   headers obligatorios: apk / apkver / spkgver / user-agent okhttp/3.12.12
///   x-request-trace + x-client-meta en rutas portalCore.
///   Respuesta: JSON EN PLANO { returnCode, errorMessage, data } — solo `data` va
///   cifrada (hex(b64(3des))) y se sustituye por su fragmento JSON descifrado.
///   returnCode != "0" → ResultException.
/// </summary>
public sealed class PortalClient
{
    private readonly HttpClient _http;
    private readonly DeviceProfile _device;
    private readonly IKeyProvider _keys;
    private readonly DomainResolver _domains;

    public PortalClient(DeviceProfile device, IKeyProvider keys, DomainResolver domains, HttpClient? http = null)
    {
        _device = device;
        _keys = keys;
        _domains = domains;
        _http = http ?? new HttpClient(new HttpClientHandler())
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestVersion = System.Net.HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    public DeviceProfile Device => _device;
    public IKeyProvider Keys => _keys;

    /// <summary>Proxy opcional (http://ip:port o socks5://…) solo para llamadas que requieren IP permitida (v8/active).</summary>
    public string? Proxy { get; set; }

    /// <summary>Overrides DNS estilo curl --resolve ("host:port:ip") — vía relay NoFace para saltar el geo-block.</summary>
    public List<string>? ResolveOverrides { get; set; }

    /// <summary>Timeout por llamada curl (seg). Se baja en reintentos con proxies — la mayoría están muertos.</summary>
    public int MaxTimeSeconds { get; set; } = 20;

    /// <summary>
    /// Si está seteado, el POST va a esta URL en vez de https://{host}{path} —
    /// relay de activación propio (p. ej. un Cloudflare Worker) que reenvía la
    /// request al portal desde otra región. El body viaja igual (3DES por TLS).
    /// </summary>
    public string? UrlOverride { get; set; }

    public async Task<JsonObject> PostAsync(
        string serviceKey, string path, JsonObject bodyJson,
        bool needEncrypt = true, bool needDecrypt = true,
        CancellationToken ct = default)
    {
        var domain = _domains.Resolve(serviceKey);
        if (string.IsNullOrEmpty(domain.First))
            throw new InvalidOperationException($"No hay dominio configurado para '{serviceKey}'");

        CommonFields.Inject(bodyJson, _device);
        var plain = bodyJson.ToJsonString();
        var wireBody = needEncrypt ? Codec.Encrypt(plain, _keys.Current) : plain;

        try
        {
            return await PostOnce(domain.First, path, wireBody, needDecrypt, ct);
        }
        catch (ResultException)
        {
            throw; // error de negocio del portal: NO es fallo de red, no hacer failover
        }
        catch (Exception) when (domain.Second != domain.First && !string.IsNullOrEmpty(domain.Second))
        {
            return await PostOnce(domain.Second, path, wireBody, needDecrypt, ct);
        }
    }

    private async Task<JsonObject> PostOnce(string host, string path, string wireBody, bool needDecrypt, CancellationToken ct)
    {
        var url = UrlOverride ?? $"https://{host}{path}";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(wireBody, Encoding.UTF8, "text/plain")
        };

        // headers obligatorios de plataforma — sin ellos portal200001
        req.Headers.TryAddWithoutValidation("apk", _device.AppId);
        req.Headers.TryAddWithoutValidation("apkver", _device.ApkVersion);
        req.Headers.TryAddWithoutValidation("spkgver", _device.SysVersion);
        req.Headers.TryAddWithoutValidation("user-agent", "okhttp/3.12.12");

        if (Trace.ForPath(path) is { } trace)
        {
            req.Headers.TryAddWithoutValidation("x-request-trace", trace.TraceId);
            req.Headers.TryAddWithoutValidation("x-client-meta", trace.Meta);
        }

        var hdrs = new Dictionary<string, string>
        {
            ["apk"] = _device.AppId,
            ["apkver"] = _device.ApkVersion,
            ["spkgver"] = _device.SysVersion,
            ["user-agent"] = "okhttp/3.12.12",
            ["content-type"] = "text/plain; charset=utf-8",
        };
        if (Trace.ForPath(path) is { } tr2)
        {
            hdrs["x-request-trace"] = tr2.TraceId;
            hdrs["x-client-meta"] = tr2.Meta;
        }
        var text = (await CurlTransport.PostAsync(url, wireBody, hdrs, ct, proxy: Proxy, resolves: ResolveOverrides,
            maxTimeSeconds: MaxTimeSeconds)).Trim();
        _ = req; // construido solo para documentar la request; transporte real = curl

        JsonObject root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject
                   ?? throw new ResultException("parse", "respuesta no-JSON");
        }
        catch (JsonException)
        {
            throw new ResultException("parse", text[..Math.Min(200, text.Length)]);
        }

        var returnCode = root["returnCode"]?.GetValue<string>() ?? "";
        if (returnCode != "0")
        {
            if (returnCode.Equals("portal400002", StringComparison.OrdinalIgnoreCase))
                returnCode = "ed2";
            throw new ResultException(returnCode, root["errorMessage"]?.GetValue<string>());
        }

        if (needDecrypt && root["data"] is JsonValue dataVal)
        {
            var enc = dataVal.GetValue<string>();
            if (!string.IsNullOrEmpty(enc))
            {
                var decryptedFragment = Codec.Decrypt(enc, _keys.Current);
                var merged = text.Replace($"\"{enc}\"", decryptedFragment);
                root = JsonNode.Parse(merged) as JsonObject ?? root;
            }
        }
        return root;
    }
}
