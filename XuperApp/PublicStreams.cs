using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace XuperApp;

/// <summary>
/// Respaldo de streams públicos FTA para canales live. El live propietario es P2P
/// (libranger-jni.so, solo arm64) y no puede reproducirse en PC; los canales que
/// existen como señal abierta se resuelven desde public_tv.json.
/// </summary>
internal static class PublicStreams
{
    private sealed record Candidate(string Url, string? Referer);

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All
    });

    private static readonly object Sync = new();
    private static Dictionary<string, Candidate[]> _map = new();
    private static DateTime _loadedAt = DateTime.MinValue;

    /// <summary>Cache por canal: no re-sondear en cada cambio de canal (TTL 10 min).</summary>
    private static readonly ConcurrentDictionary<string, ((string Url, string? Referer)? Hit, DateTime At)> Cache = new();

    /// <summary>Devuelve el primer candidato que responde con un m3u8 válido, o null.</summary>
    public static async Task<(string Url, string? Referer)?> ResolveAsync(string channelName, CancellationToken ct)
    {
        var candidates = Lookup(channelName);
        if (candidates.Length == 0) return null;

        var key = Normalize(channelName);
        if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(10))
            return hit.Hit;

        // Sonda todos en paralelo pero respeta el orden de preferencia del JSON.
        var probes = new Task<bool>[candidates.Length];
        for (var i = 0; i < candidates.Length; i++)
            probes[i] = ProbeAsync(candidates[i], ct);
        try { await Task.WhenAll(probes).WaitAsync(ct); } catch { return null; }

        (string Url, string? Referer)? result = null;
        for (var i = 0; i < candidates.Length && result == null; i++)
            if (probes[i] is { Status: TaskStatus.RanToCompletion, Result: true })
                result = (candidates[i].Url, candidates[i].Referer);
        Cache[key] = (result, DateTime.UtcNow);
        return result;
    }

    private static Candidate[] Lookup(string channelName)
    {
        var map = Map();
        var key = Normalize(channelName);
        if (map.TryGetValue(key, out var exact)) return exact;
        // Segundo intento: algunos canales agregan región ("CNNCHILE" vs "CNNCHILEUS").
        foreach (var (k, v) in map)
            if (key.StartsWith(k, StringComparison.Ordinal) || k.StartsWith(key, StringComparison.Ordinal))
                return v;
        return Array.Empty<Candidate>();
    }

    private static Dictionary<string, Candidate[]> Map()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "public_tv.json");
        try
        {
            var mtime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            lock (Sync)
            {
                if (mtime != DateTime.MinValue && mtime != _loadedAt)
                {
                    var parsed = new Dictionary<string, Candidate[]>(StringComparer.OrdinalIgnoreCase);
                    var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                    if (root != null)
                        foreach (var (name, node) in root)
                        {
                            if (name.StartsWith('_') || node is not JsonArray list) continue;
                            var cands = new List<Candidate>();
                            foreach (var entry in list.OfType<JsonObject>())
                            {
                                var url = entry?["url"]?.GetValue<string>();
                                if (!string.IsNullOrEmpty(url))
                                    cands.Add(new Candidate(url, entry?["referer"]?.GetValue<string>()));
                            }
                            if (cands.Count > 0) parsed[Normalize(name)] = cands.ToArray();
                        }
                    _map = parsed;
                    _loadedAt = mtime;
                }
            }
        }
        catch { }
        return _map;
    }

    private static async Task<bool> ProbeAsync(Candidate c, CancellationToken ct)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(7));
            using var req = new HttpRequestMessage(HttpMethod.Get, c.Url);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            if (c.Referer != null) req.Headers.Referrer = new Uri(c.Referer);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!res.IsSuccessStatusCode) return false;
            var buf = new byte[8192];
            var stream = await res.Content.ReadAsStreamAsync(linked.Token);
            var read = await stream.ReadAsync(buf, linked.Token);
            if (read <= 0) return false;
            var body = Encoding.ASCII.GetString(buf, 0, read);
            if (body.Contains("EXTM3U") || body.Contains("EXT-X-")) return true;
            // Algunos servidores sirven MPEG-TS crudo sin playlist.
            var mime = res.Content.Headers.ContentType?.MediaType ?? "";
            return mime.Contains("video") || mime.Contains("mp2t") || c.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>"DW EN ESPAÑOL HD" → "DWENESPANOL" — mayúsculas, sin acentos, sin sufijo HD/FHD.</summary>
    private static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.ToUpperInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        }
        var s = sb.ToString();
        foreach (var suf in new[] { "FULLHD", "FHD", "HDTV", "HD", "SD" })
            if (s.EndsWith(suf, StringComparison.Ordinal) && s.Length > suf.Length + 2)
                { s = s[..^suf.Length]; break; }
        return s;
    }
}
