using System.Text.Json;
using System.Text.Json.Nodes;
using XuperCore;

/// <summary>
/// XuperCli — cliente de consola Xuper TV (com.android.mgstxNF) para Windows.
/// Todo el flujo validado en producción (ver ANALISIS.md).
///
///   XuperCli auth                      bootstrap: snToken → active → session.json
///                                      (OJO: active geo-bloqueado en algunas IPs)
///   XuperCli import <userId> <userToken> <sn>   importar sesión (p.ej. de la app)
///   XuperCli session                   ver sesión actual
///   XuperCli slb                       CDNs del slb + estado de validación
///   XuperCli columns                   columnas raíz del portal
///   XuperCli contents <columnId>       contenido de una columna
///   XuperCli vod <contentId>           startPlayVOD: license + media_code
///   XuperCli play <mediaCode>          cadena completa → URL reproducible
///   XuperCli live <channelCode>        URL m3u8 de canal en directo
/// </summary>

var baseDir = AppContext.BaseDirectory;
var jsonOpts = new JsonSerializerOptions { WriteIndented = true };

// ---- configuración persistente ----
var domainsPath = Path.Combine(baseDir, "domains.json");
if (!File.Exists(domainsPath))
{
    File.WriteAllText(domainsPath, JsonSerializer.Serialize(new Dictionary<string, string[]>
    {
        ["portal"] = new[] { "eajmnp.hcgv1dt8.com", "vgwbm.uwfyobivh.com" },
    }, jsonOpts));
}
var domains = new DomainResolver(domainsPath);
var keys = new MutableKeyProvider(Codec.EffectiveWireKey());
var device = DeviceProfile.Production;
var portal = new PortalClient(device, keys, domains);

var sessionPath = Path.Combine(baseDir, "session.json");
Session LoadSession()
{
    if (File.Exists(sessionPath))
        return JsonSerializer.Deserialize<Session>(File.ReadAllText(sessionPath)) ?? new Session();
    return new Session();
}
void SaveSession(Session s)
{
    File.WriteAllText(sessionPath, JsonSerializer.Serialize(s, jsonOpts));
    device.PortalCode = s.PortalCode;
    device.Sn = s.Sn;
}

var session = LoadSession();
if (!string.IsNullOrEmpty(session.Sn)) device.Sn = session.Sn;
if (!string.IsNullOrEmpty(session.PortalCode)) device.PortalCode = session.PortalCode;

if (args.Length == 0)
{
    Console.WriteLine("uso: XuperCli <auth|import|session|slb|columns|contents|vod|play|live> ...");
    return 2;
}

try
{
    switch (args[0])
    {
        case "auth":
        {
            string? proxy = null;
            var pi = Array.IndexOf(args, "--proxy");
            if (pi >= 0 && pi + 1 < args.Length) proxy = args[pi + 1];
            Console.Write("NoFace DoH: resolviendo relays del portal ... ");
            var relayOverrides = await NoFace.ResolveOverridesAsync(
                new[] { "eajmnp.hcgv1dt8.com", "vgwbm.uwfyobivh.com", "rokbd.ysrkwctjg.com" },
                cachePath: Path.Combine(baseDir, "relays.json"));
            Console.WriteLine(relayOverrides.Count > 0 ? $"{relayOverrides.Count} relays" : "sin relays (directo)");
            portal.ResolveOverrides = relayOverrides.Count > 0 ? relayOverrides : null;
            Console.WriteLine($"bootstrap: v3/snToken → v8/active ...{(proxy != null ? $" (active vía proxy {proxy})" : "")}");
            var auth = new Auth(portal);
            session = await auth.BootstrapAsync(proxy: proxy);
            session.PortalCode = "masnew";
            SaveSession(session);
            Console.WriteLine($"OK  userId={session.UserId} userToken={session.UserToken}");
            Console.WriteLine($"    sn={session.Sn} activeTime={session.ActiveTime}");
            return 0;
        }

        case "import" when args.Length >= 4:
        {
            session = new Session { UserId = args[1], UserToken = args[2], Sn = args[3], PortalCode = "masnew" };
            SaveSession(session);
            Console.WriteLine("sesión importada y guardada en session.json");
            return 0;
        }

        case "session":
        {
            Console.WriteLine(JsonSerializer.Serialize(session, jsonOpts));
            return 0;
        }

        case "slb":
        {
            var cat = new Catalog(portal, session);
            var cdns = await cat.GetSlbInfoAsync();
            Console.WriteLine($"cdn_list: {cdns.Count}");
            foreach (var c in cdns)
                Console.WriteLine($"  [{c.Tag,-7}] {c.MainAddr}  (spare: {c.SparedAddr})  tags firmados: {string.Join(",", c.UrlParams.Keys)}");
            return 0;
        }

        case "columns":
        {
            var cat = new Catalog(portal, session);
            var resp = await cat.GetColumnContentsAsync();
            PrintData(resp);
            return 0;
        }

        case "contents" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            var resp = await cat.GetColumnContentsAsync(int.Parse(args[1]));
            PrintData(resp);
            return 0;
        }

        case "data" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            var resp = await cat.GetItemDataAsync(args[1], args.Length > 2 ? args[2] : "1");
            PrintData(resp);
            return 0;
        }

        case "next" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            var resp = await cat.GetNextColumnsAsync(args[1]);
            PrintData(resp);
            return 0;
        }

        case "genre":
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.FilterGenreAsync());
            return 0;
        }

        case "filter":
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.FilterByContentAsync(
                columnId: args.Length > 1 ? int.Parse(args[1]) : null,
                tags: args.Length > 2 ? args[2] : null,
                originalCountry: args.Length > 3 ? args[3] : null,
                year: args.Length > 4 ? args[4] : null,
                audio: args.Length > 5 ? args[5] : null));
            return 0;
        }

        case "shelve" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.GetShelveDataAsync(int.Parse(args[1]),
                args.Length > 2 ? args[2] : "3",
                pageNum: args.Length > 3 ? int.Parse(args[3]) : 1,
                pageSize: args.Length > 4 ? int.Parse(args[4]) : 60,
                numDisplay: args.Length > 5 ? int.Parse(args[5]) : 1));
            return 0;
        }

        case "raw" when args.Length >= 3:
        {
            var body = JsonNode.Parse(File.ReadAllText(args[2]))!.AsObject();
            body["userId"] = session.UserId;
            body["userToken"] = session.UserToken;
            body["portalCode"] = session.PortalCode;
            PrintData(await portal.PostAsync("portal", args[1], body));
            return 0;
        }

        case "search" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.SearchAsync(args[1],
                args.Length > 2 ? args[2] : "3",
                args.Length > 3 ? int.Parse(args[3]) : 1,
                args.Length > 4 ? int.Parse(args[4]) : 25));
            return 0;
        }

        case "byperson" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.GetItemByPersonAsync(args[1]));
            return 0;
        }

        case "person" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            PrintData(await cat.GetPersonAsync(args[1], args.Length > 2 ? args[2] : "0"));
            return 0;
        }

        case "vod" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            var resp = await cat.StartPlayVodAsync(args[1],
                seriesContentId: args.Length > 2 ? args[2] : "");
            PrintData(resp);
            return 0;
        }

        case "play" when args.Length >= 2:
        {
            var mediaCode = args[1];
            Console.WriteLine("slb...");
            var cat = new Catalog(portal, session);
            var cdns = await cat.GetSlbInfoAsync();
            Console.WriteLine($"{cdns.Count} cdns — probando validación...");
            var resolver = new StreamResolver();
            var hit = await resolver.ResolveVodAsync(cdns, mediaCode);
            if (hit is null)
            {
                Console.WriteLine("NINGÚN CDN respondió — ni bare ni firmado");
                return 1;
            }
            Console.WriteLine();
            Console.WriteLine($"URL JUGABLE ({(hit.Value.Signed ? "firmada" : "bare")}, host {hit.Value.Host}):");
            Console.WriteLine(hit.Value.Url);
            Console.WriteLine();
            Console.WriteLine($"reproduce con:  mpv \"{hit.Value.Url}\"");
            return 0;
        }

        case "live" when args.Length >= 2:
        {
            var cat = new Catalog(portal, session);
            var cdns = await cat.GetSlbInfoAsync();
            var resolver = new StreamResolver();
            var hit = await resolver.ResolveLiveAsync(cdns, args[1]);
            if (hit is null)
            {
                Console.WriteLine("ningún CDN live respondió");
                return 1;
            }
            Console.WriteLine($"URL LIVE: {hit.Value.Url}");
            Console.WriteLine($"reproduce con:  mpv \"{hit.Value.Url}\"");
            return 0;
        }

        default:
            Console.WriteLine("comando desconocido o args insuficientes");
            return 2;
    }
}
catch (ResultException ex)
{
    Console.Error.WriteLine($"error portal: {ex.Message}");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.GetType().Name}: {ex.Message}");
    if (ex.InnerException != null) Console.Error.WriteLine($"inner: {ex.InnerException.Message}");
    return 1;
}

void PrintData(JsonObject resp)
{
    var data = resp["data"];
    Console.WriteLine(data != null
        ? data.ToJsonString(jsonOpts)
        : resp.ToJsonString(jsonOpts));
}
