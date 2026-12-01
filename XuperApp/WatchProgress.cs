using System.IO;
using System.Text.Json;

namespace XuperApp;

/// <summary>
/// "Seguir viendo" + historial: última posición por contentId (película o episodio),
/// persistida en %LocalAppData%\XuperPC\watch_progress.json. >94% visto = Done
/// (queda en el historial pero ya no ofrece continuar).
/// </summary>
internal static class WatchProgress
{
    private const int MinMs = 15_000;        // menos de 15s vistos no cuenta
    private const double DoneRatio = 0.94;

    public sealed class Entry
    {
        public long Pos { get; set; }
        public long Dur { get; set; }
        public string? Series { get; set; }
        public string? Ep { get; set; }
        public string? Season { get; set; }
        public string? Name { get; set; }
        public string? Art { get; set; }
        public string? Poster { get; set; }
        public bool Done { get; set; }
        public long Updated { get; set; }
    }

    public sealed record HistoryItem(string Id, string? SeriesId, string? Name,
        string? Art, string? Poster, string? Season, string? Ep, bool Done);

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "XuperPC", "watch_progress.json");

    private static Dictionary<string, Entry>? _map;
    private static bool _dirty;

    private static Dictionary<string, Entry> Map
    {
        get
        {
            if (_map != null) return _map;
            try
            {
                _map = File.Exists(FilePath)
                    ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath)) ?? []
                    : [];
            }
            catch { _map = []; }
            return _map;
        }
    }

    /// <summary>Actualiza la posición (en memoria — llamar Flush para persistir).</summary>
    public static void Update(string contentId, long posMs, long durMs,
        string? seriesId = null, string? epLabel = null, string? seasonLabel = null,
        string? name = null, string? art = null, string? poster = null)
    {
        Map.TryGetValue(contentId, out var old);
        if (durMs > 0 && posMs >= durMs * DoneRatio)
        {
            // terminado: queda en el historial pero sin progreso pendiente
            Map[contentId] = new Entry
            {
                Pos = durMs, Dur = durMs, Series = seriesId, Ep = epLabel, Season = seasonLabel,
                Name = name ?? old?.Name, Art = art ?? old?.Art, Poster = poster ?? old?.Poster,
                Done = true, Updated = Environment.TickCount64
            };
            _dirty = true;
            return;
        }
        if (posMs < MinMs && old == null) return;
        Map[contentId] = new Entry
        {
            Pos = posMs, Dur = durMs, Series = seriesId, Ep = epLabel, Season = seasonLabel,
            Name = name ?? old?.Name, Art = art ?? old?.Art, Poster = poster ?? old?.Poster,
            Done = false, Updated = Environment.TickCount64
        };
        _dirty = true;
    }

    public static void Flush()
    {
        if (!_dirty || _map == null) return;
        _dirty = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_map));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }

    public static (long Pos, long Dur)? Get(string contentId) =>
        Map.TryGetValue(contentId, out var e) && !e.Done ? (e.Pos, e.Dur) : null;

    /// <summary>Último episodio no terminado de una serie (para el botón "Continuar").</summary>
    public static (string Id, long Pos, string? Ep, string? Season)? ForSeries(string seriesId)
    {
        var hit = Map.Where(kv => kv.Value.Series == seriesId && !kv.Value.Done)
                     .OrderByDescending(kv => kv.Value.Updated)
                     .FirstOrDefault();
        return hit.Value == null ? null : (hit.Key, hit.Value.Pos, hit.Value.Ep, hit.Value.Season);
    }

    /// <summary>Historial: una entrada por serie (la más reciente) + películas, todo por fecha.</summary>
    public static List<HistoryItem> History()
    {
        return Map
            .OrderByDescending(kv => kv.Value.Updated)
            .GroupBy(kv => kv.Value.Series ?? kv.Key)
            .Select(g => g.OrderByDescending(kv => kv.Value.Updated).First())
            .OrderByDescending(kv => kv.Value.Updated)
            .Select(kv => new HistoryItem(kv.Key, kv.Value.Series, kv.Value.Name,
                kv.Value.Art, kv.Value.Poster, kv.Value.Season, kv.Value.Ep, kv.Value.Done))
            .ToList();
    }
}
