using System.Text.Json.Nodes;

namespace XuperCore;

/// <summary>
/// Sistema de noticias del portal — org.model.notice.NoteService del APK:
///   GET http://{dominio_notice}/notice/api/get_notice?pkg={pkg}&v={ver}&sn={sn}&userId={uid}&language={lang}
/// Poll cada 20 min. NoteInfo{status,type,duration,info,inner[]}: status=="1" activa
/// el marquee; inner[] son avisos por canal (channels[] matcheados por nombre).
/// Los dominios notice viven en domains.json bajo "notice" (baked: zxiws/nxiqj).
/// </summary>
public sealed record NoticeInner(List<string> Channels, string Info, long Duration)
{
    public bool HasText => !string.IsNullOrWhiteSpace(Info);
}

public sealed record NoticeInfo(string Status, string Type, long Duration, string Info, List<NoticeInner> Inner)
{
    public bool Active => Status == "1";
    public bool HasText => !string.IsNullOrWhiteSpace(Info);
    public IEnumerable<NoticeInner> ChannelEntries => Inner.Where(i => i.HasText);
}

public static class NoticeClient
{
    public static readonly string[] DefaultDomains =
        ["zxiws.tcgwhnvym.com", "nxiqj.jgrqyxupl.com"];

    public static async Task<NoticeInfo?> GetAsync(
        IEnumerable<string> domains, string pkg, int versionCode, string sn, string userId,
        string language = "en", CancellationToken ct = default)
    {
        var query = $"pkg={pkg}&v={versionCode}&sn={sn}&userId={userId}&language={language}";
        foreach (var domain in domains.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var text = await CurlTransport.GetAsync(
                    $"http://{domain.Trim()}/notice/api/get_notice?{query}", ct: ct);
                if (Parse(text) is { } info) return info;
            }
            catch { }
        }
        return null;
    }

    private static NoticeInfo? Parse(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) return null;
            var inner = new List<NoticeInner>();
            if (root["inner"] is JsonArray entries)
                foreach (var entry in entries.OfType<JsonObject>())
                {
                    var channels = (entry["channels"] as JsonArray ?? [])
                        .Select(c => c?.GetValue<string>() ?? "").Where(c => c.Length > 0).ToList();
                    inner.Add(new NoticeInner(channels,
                        entry["info"]?.GetValue<string>() ?? "",
                        entry["duration"] is JsonValue d && d.TryGetValue<long>(out var dv) ? dv : 0));
                }
            return new NoticeInfo(
                root["status"]?.GetValue<string>() ?? "0",
                root["type"]?.GetValue<string>() ?? "",
                root["duration"] is JsonValue dur && dur.TryGetValue<long>(out var dvv) ? dvv : 0,
                root["info"]?.GetValue<string>() ?? "",
                inner);
        }
        catch
        {
            return null;
        }
    }
}
