using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Serialization;

namespace XuperApp;

internal sealed record LocalMedia(string Title, Uri Source)
{
    private static readonly HttpClient PlaylistClient = new()
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 8 * 1024 * 1024,
    };

    [JsonIgnore]
    public string Location => Source.IsFile ? Source.LocalPath : Source.IdnHost;

    [JsonIgnore]
    public string Key => Source.IsFile ? Source.LocalPath.ToUpperInvariant() : Source.AbsoluteUri;

    public static bool Supports(Uri source) =>
        source.IsAbsoluteUri && (source.IsFile || source.Scheme is "http" or "https");

    public static LocalMedia FromFile(string path) => FromSource(new Uri(Path.GetFullPath(path)), title: null);

    public static async Task<IReadOnlyList<LocalMedia>> ReadPlaylistAsync(string path, CancellationToken ct)
    {
        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(path, new UTF8Encoding(false, throwOnInvalidBytes: true), ct)
                .ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            lines = await File.ReadAllLinesAsync(path, Encoding.Latin1, ct).ConfigureAwait(false);
        }

        return ParsePlaylist(lines, FromFile(path).Source, manifest: null, ct);
    }

    public static async Task<IReadOnlyList<LocalMedia>> ReadWebPlaylistAsync(Uri uri, CancellationToken ct)
    {
        using var response = await PlaylistClient.GetAsync(uri, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.TrimStart().StartsWith('<')) throw new InvalidDataException("El enlace devolvió una página.");
        var origin = response.RequestMessage?.RequestUri ?? uri;
        return ParsePlaylist(text.Split('\n'), origin, uri, ct);
    }

    private static IReadOnlyList<LocalMedia> ParsePlaylist(string[] lines, Uri origin, Uri? manifest, CancellationToken ct)
    {
        // HLS directives apply to the entire manifest and its segments belong to VLC.
        if (lines.Any(line => line.TrimStart().StartsWith("#EXT-X-", StringComparison.OrdinalIgnoreCase)))
            return [FromSource(manifest ?? origin, title: null)];

        var directory = origin.IsFile ? Path.GetDirectoryName(origin.LocalPath) : null;
        var entries = new List<LocalMedia>();
        string? title = null;
        foreach (var raw in lines)
        {
            ct.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                title = PlaylistTitle(line);
                continue;
            }
            if (line.StartsWith('#')) continue;

            var source = ParseSource(line, origin, directory);
            if (source != null) entries.Add(FromSource(source, title));
            title = null;
        }
        return entries;
    }

    private static LocalMedia FromSource(Uri source, string? title)
    {
        var name = source.IsFile ? Path.GetFileNameWithoutExtension(source.LocalPath)
            : Uri.UnescapeDataString(source.Segments.LastOrDefault()?.TrimEnd('/') ?? "");
        return new LocalMedia(!string.IsNullOrWhiteSpace(title) ? title
            : !string.IsNullOrWhiteSpace(name) ? name : source.IdnHost, source);
    }

    private static Uri? ParseSource(string line, Uri origin, string? directory)
    {
        if (line.Length >= 2 && line.StartsWith('"') && line.EndsWith('"'))
            line = line[1..^1];
        if (line.Length == 0) return null;
        if (directory == null)
            return Uri.TryCreate(origin, line, out var web) && web.Scheme is "http" or "https" ? web : null;
        if (Uri.TryCreate(line, UriKind.Absolute, out var absolute))
            return Supports(absolute) ? absolute : null;

        try
        {
            return new Uri(Path.GetFullPath(line, directory));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static string? PlaylistTitle(string line)
    {
        var quoted = false;
        for (var index = 8; index < line.Length; index++)
        {
            if (line[index] == '"') quoted = !quoted;
            if (line[index] == ',' && !quoted) return line[(index + 1)..].Trim();
        }
        return null;
    }
}
