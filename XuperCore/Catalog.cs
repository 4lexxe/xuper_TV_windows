using System.Text.Json.Nodes;

namespace XuperCore;

/// <summary>Un CDN de la slb con sus params firmados por tag.</summary>
public sealed class CdnEntry
{
    public string MainAddr { get; set; } = "";
    public string SparedAddr { get; set; } = "";
    public string Tag { get; set; } = "";
    public string CdnType { get; set; } = "";
    /// <summary>tag ("free", "short"...) → query string firmada por el server.</summary>
    public Dictionary<string, string> UrlParams { get; } = new();

    public IEnumerable<string> Hosts()
    {
        var main = MainAddr.Replace("http://", "").TrimEnd('/');
        var spare = SparedAddr.Replace("http://", "").TrimEnd('/');
        if (!string.IsNullOrEmpty(main)) yield return main;
        if (!string.IsNullOrEmpty(spare) && spare != main) yield return spare;
    }
}

/// <summary>
/// Catálogo y streaming — validado end-to-end en producción:
///   v3/getColumnContents → columnas y contenido
///   v15/getSlbInfo       → cdn_list + params firmados por el server
///   v10/startPlayVOD     → media_code + license + subtitles
///   URL vod final:  http://{cdn}/vod/{mediaCode}_media.ts[?params]
///   URL live:       http://{cdn}/live/cyx_{channel}[_720p].m3u8
/// LA MITAD de los CDNs no validan firma: estrategia = probar bare hasta un 206.
/// </summary>
public sealed class Catalog
{
    private readonly PortalClient _portal;
    private readonly Session _session;

    public Catalog(PortalClient portal, Session session)
    {
        _portal = portal;
        _session = session;
    }

    private JsonObject AuthBody()
    {
        return new JsonObject
        {
            ["userId"] = _session.UserId,
            ["userToken"] = _session.UserToken,
            ["portalCode"] = _session.PortalCode,
        };
    }

    /// <summary>Columnas raíz o contenido de una columna (pageSize grande = todo de una).</summary>
    public async Task<JsonObject> GetColumnContentsAsync(int? columnId = null, int pageNum = 1, int pageSize = 1000, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["isAv1"] = "0";
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        if (columnId.HasValue)
        {
            body["columnId"] = columnId.Value;
            body["specialFlag"] = "0";
        }
        return await _portal.PostAsync("portal", "/api/portalCore/v3/getColumnContents", body, ct: ct);
    }

    /// <summary>
    /// getNextColumns — filas de colecciones de una columna padre.
    /// columnCode = el campo "code" de la columna padre ("masnew_movies", etc).
    /// Respuesta: recommendList[] — cada fila tiene assetList[] con los contenidos.
    /// (con el code GUID de una colección hija devuelve data vacío).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, JsonObject Resp)> _nextColsCache = new();

    /// <summary>Descarta el caché de getNextColumns — para refresh manual (F5/botón recargar).</summary>
    public void InvalidateNextColumns() => _nextColsCache.Clear();

    public async Task<JsonObject> GetNextColumnsAsync(string columnCode, int pageNum = 1, int pageSize = 100, CancellationToken ct = default)
    {
        var cacheKey = $"{columnCode}:{pageNum}:{pageSize}";
        if (_nextColsCache.TryGetValue(cacheKey, out var hit) && hit.At > DateTimeOffset.UtcNow.AddMinutes(-5))
            return hit.Resp; // las secciones cambian de a minutos — el APK también cachea
        var body = AuthBody();
        body["columnCode"] = columnCode;
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        body["version"] = "";
        var resp = await _portal.PostAsync("portal", "/api/portalCore/getNextColumns", body, ct: ct);
        _nextColsCache[cacheKey] = (DateTimeOffset.UtcNow, resp);
        return resp;
    }

    /// <summary>v6/getLiveData — canales de una columna live (columnId numérico).</summary>
    public async Task<JsonObject> GetLiveDataByColumnAsync(int columnId, int pageNum = 1, int pageSize = 3000, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["columnId"] = columnId;
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        body["dataVersion"] = "";
        body["expireTimeStr"] = "";
        return await _portal.PostAsync("portal", "/api/portalCore/v6/getLiveData", body, ct: ct);
    }

    /// <summary>getRecommendColumnContents — filas de colecciones de la home.</summary>
    public async Task<JsonObject> GetRecommendColumnContentsAsync(CancellationToken ct = default)
    {
        return await _portal.PostAsync("portal", "/api/portalCore/getRecommendColumnContents", AuthBody(), ct: ct);
    }

    /// <summary>
    /// v4/getItemData — detalle de un contenido (sinopsis, actores, posters).
    /// type: "1" movies (data.type==1), "0" series/containers (data.type==0 → simpleProgramList con episodios).
    /// </summary>
    public async Task<JsonObject> GetItemDataAsync(string contentId, string type = "1", CancellationToken ct = default)
    {
        var body = AuthBody();
        body["contentId"] = contentId;
        body["language"] = "en";
        body["macAddr"] = "02:00:00:00:00:00";
        body["sortType"] = "0";
        body["type"] = type;
        return await _portal.PostAsync("portal", "/api/portalCore/v4/getItemData", body, ct: ct);
    }

    /// <summary>
    /// v3/filterGenre — facetas de la pantalla Explorar del APK:
    /// géneros, países, años, idiomas y audio disponibles para filtrar.
    /// OJO: language es el idioma de la app — el APK solo envía zh/en/pt ("en" para español).
    /// </summary>
    public async Task<JsonObject> FilterGenreAsync(CancellationToken ct = default)
    {
        var body = AuthBody();
        body["language"] = "en";
        return await _portal.PostAsync("portal", "/api/portalCore/v3/filterGenre", body, ct: ct);
    }

    /// <summary>
    /// v3/filterByContent — resultados de la pantalla Explorar.
    /// Bean: {userToken,userId,portalCode,originalCountry,tags,year,audio,columnId,language=app,pageSize,pageNum}.
    /// Los filtros nulos se omiten. language = idioma de la app ("en"), no un filtro.
    /// </summary>
    public async Task<JsonObject> FilterByContentAsync(
        int? columnId, string? tags, string? originalCountry, string? year,
        string? audio, int pageNum = 1, int pageSize = 60, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["language"] = "en";
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        if (columnId.HasValue) body["columnId"] = columnId.Value;
        if (tags != null) body["tags"] = tags;
        if (originalCountry != null) body["originalCountry"] = originalCountry;
        if (year != null) body["year"] = year;
        if (audio != null) body["audio"] = audio;
        return await _portal.PostAsync("portal", "/api/portalCore/v3/filterByContent", body, ct: ct);
    }

    /// <summary>
    /// v3/getShelveData — página completa de una colección ("ver todo" de una fila).
    /// columnId = id de la fila hija de recommendList; columnType = su "type".
    /// </summary>
    public async Task<JsonObject> GetShelveDataAsync(int columnId, string columnType = "2", int pageNum = 1, int pageSize = 60, int numDisplay = 1, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["columnId"] = columnId;
        body["columnType"] = columnType;
        body["encryptVersion"] = 1;
        body["numDisplay"] = numDisplay;
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        return await _portal.PostAsync("portal", "/api/portalCore/v3/getShelveData", body, ct: ct);
    }

    /// <summary>getItemByPerson — filmografía de un actor/director (puId de getPerson).</summary>
    public async Task<JsonObject> GetItemByPersonAsync(string puId, string type = "", int pageNum = 1, int pageSize = 60, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["puId"] = puId;
        body["type"] = type;
        body["macAddr"] = "02:00:00:00:00:00";
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        return await _portal.PostAsync("portal", "/api/portalCore/getItemByPerson", body, ct: ct);
    }

    /// <summary>getPerson — personas (elenco) de un contenido.</summary>
    public async Task<JsonObject> GetPersonAsync(string contentId, string type = "0", CancellationToken ct = default)
    {
        var body = AuthBody();
        body["contentId"] = contentId;
        body["type"] = type;
        body["macAddr"] = "02:00:00:00:00:00";
        body["imdb"] = "";
        return await _portal.PostAsync("portal", "/api/portalCore/getPerson", body, ct: ct);
    }

    /// <summary>searchResourceOrPerson — búsqueda global del APK (type=3 QINIU vod, type=4 AWS).</summary>
    public async Task<JsonObject> SearchAsync(string value, string type = "3", int pageNum = 1, int pageSize = 25, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["value"] = value;
        body["type"] = type;
        body["pageNum"] = pageNum;
        body["pageSize"] = pageSize;
        return await _portal.PostAsync("portal", "/api/portalCore/searchResourceOrPerson", body, ct: ct);
    }

    /// <summary>v15/getSlbInfo — la pieza clave: CDNs + params firmados.</summary>
    public async Task<List<CdnEntry>> GetSlbInfoAsync(CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["appParams"] = "",
            ["appVer"] = _portal.Device.ApkVersion,
            ["encMediaSupported"] = 1,
            ["hasPay"] = _session.HasPay,
            ["lang"] = _portal.Device.AppLanguage,
            ["liveCodeList"] = new JsonArray("masnew_live"),
            ["pipFlag"] = "0",
            ["portalCode"] = _session.PortalCode,
            ["reserve1"] = _portal.Device.Reserve1,
            ["type"] = "merge",
            ["userId"] = _session.UserId,
            ["userIdentity"] = _session.UserIdentity,
            ["userToken"] = _session.UserToken,
        };
        var resp = await _portal.PostAsync("portal", "/api/portalCore/v15/getSlbInfo", body, ct: ct);
        var data = resp["data"] as JsonObject ?? resp;
        var list = new List<CdnEntry>();
        if (data?["cdn_list"] is JsonArray cdns)
        {
            foreach (var node in cdns)
            {
                if (node is not JsonObject c) continue;
                var entry = new CdnEntry
                {
                    MainAddr = c["main_addr"]?.GetValue<string>() ?? "",
                    SparedAddr = c["spared_addr"]?.GetValue<string>() ?? "",
                    Tag = c["tag"]?.GetValue<string>() ?? "",
                    CdnType = c["cdn_type"]?.ToString() ?? "",
                };
                if (c["url_list"] is JsonArray urls)
                {
                    foreach (var u in urls)
                    {
                        if (u is not JsonObject uo) continue;
                        var tag = uo["tag"]?.GetValue<string>() ?? "";
                        var url = uo["url"]?.GetValue<string>() ?? "";
                        if (!string.IsNullOrEmpty(tag) && !string.IsNullOrEmpty(url))
                            entry.UrlParams[tag] = url;
                    }
                }
                list.Add(entry);
            }
        }
        return list;
    }

    /// <summary>v10/startPlayVOD → data con licenseList (media_code) etc.</summary>
    public async Task<JsonObject> StartPlayVodAsync(string contentId, string seriesContentId = "", int startTime = 0, CancellationToken ct = default)
    {
        var body = AuthBody();
        body["authType"] = "";
        body["columnId"] = 0;
        body["contentId"] = contentId;
        body["seriesContentId"] = seriesContentId;
        body["startTime"] = startTime;
        body["type"] = "1";
        return await _portal.PostAsync("portal", "/api/portalCore/v10/startPlayVOD", body, ct: ct);
    }

}

/// <summary>
/// Constructor y verificador de URLs de stream. Estrategia validada en producción:
/// iterar los CDNs vod, probar la URL bare con Range — la mitad no validan firma
/// (206). Si ninguno responde bare, se reintenta con los params firmados del slb.
/// </summary>
public sealed class StreamResolver
{
    private readonly HttpClient _http;

    public StreamResolver(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Ranger/4.9.4-17294ac0");
    }

    public static string VodUrl(string host, string mediaCode, string? signedParams = null)
    {
        var bare = $"http://{host}/vod/{mediaCode}_media.ts";
        return string.IsNullOrEmpty(signedParams) ? bare : $"{bare}?{signedParams}";
    }

    /// <summary>Prueba una URL con Range 0-511; devuelve true si 200/206.</summary>
    public async Task<bool> ProbeAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 511);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)resp.StatusCode;
            return code is 200 or 206;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resuelve la mejor URL jugable para un media_code vod.
    /// Devuelve (url, host, needsSigned) o null si ningún CDN responde.
    /// </summary>
    public async Task<(string Url, string Host, bool Signed)?> ResolveVodAsync(
        IEnumerable<CdnEntry> cdns, string mediaCode, string licenseTag = "free", CancellationToken ct = default)
    {
        // 1ª pasada: bare en los CDNs vod (la mayoría no valida nada)
        var vodCdns = cdns.Where(c => c.Tag == "vod").ToList();
        foreach (var cdn in vodCdns)
        {
            foreach (var host in cdn.Hosts())
            {
                var url = VodUrl(host, mediaCode);
                if (await ProbeAsync(url, ct))
                    return (url, host, false);
            }
        }
        // 2ª pasada: con params firmados del server
        foreach (var cdn in vodCdns)
        {
            var tag = cdn.UrlParams.ContainsKey(licenseTag) ? licenseTag
                    : cdn.UrlParams.Keys.FirstOrDefault();
            if (tag == null) continue;
            var signed = cdn.UrlParams[tag];
            foreach (var host in cdn.Hosts())
            {
                var url = VodUrl(host, mediaCode, signed + $"&media_code={mediaCode}");
                if (await ProbeAsync(url, ct))
                    return (url, host, true);
            }
        }
        return null;
    }

    /// <summary>Resuelve URL m3u8 para un canal live (cyx_...). Live sí valida: se firma con url_list del slb.</summary>
    public async Task<(string Url, string Host)?> ResolveLiveAsync(
        IEnumerable<CdnEntry> cdns, string channelCode, string quality = "720p", CancellationToken ct = default)
    {
        var suffix = string.IsNullOrEmpty(quality) ? "" : $"_{quality}";
        if (channelCode.EndsWith("_720p") || channelCode.EndsWith("_1080p")) suffix = "";
        var liveCdns = cdns.Where(c => c.Tag == "live").ToList();
        string[] Paths(string host) => host.Contains('/')
            ? new[] { $"http://{host.TrimEnd('/')}/live/{channelCode}{suffix}.m3u8",
                      $"http://{host.TrimEnd('/')}/{channelCode}{suffix}.m3u8",
                      $"http://{host.Split('/')[0]}/live/{channelCode}{suffix}.m3u8" }
            : new[] { $"http://{host}/live/{channelCode}{suffix}.m3u8" };
        // 1ª pasada: con params firmados (live sí los exige)
        foreach (var cdn in liveCdns)
        {
            var tag = cdn.UrlParams.ContainsKey("free") ? "free" : cdn.UrlParams.Keys.FirstOrDefault();
            if (tag == null) continue;
            var signed = cdn.UrlParams[tag];
            foreach (var host in cdn.Hosts())
            foreach (var p in Paths(host))
                if (await ProbeAsync($"{p}?{signed}", ct))
                    return ($"{p}?{signed}", host);
        }
        // 2ª pasada: bare, por si algún CDN no valida
        foreach (var cdn in liveCdns)
        {
            foreach (var host in cdn.Hosts())
            foreach (var p in Paths(host))
                if (await ProbeAsync(p, ct))
                    return (p, host);
        }
        return null;
    }
}
