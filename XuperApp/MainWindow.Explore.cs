using System.Windows;
using System.Windows.Controls;

namespace XuperApp;

/// <summary>
/// Sección EXPLORAR del APK. En el APK original usa v3/filterGenre + v3/filterByContent,
/// pero este portal rechaza esos endpoints (error de parámetros) — implementación
/// equivalente client-side: chips de género generados de los tags del índice global
/// + grilla paginada local.
/// </summary>
public partial class MainWindow
{
    private const int ExplorePageSize = 90;
    private bool _exploreActive;
    private List<CatalogItem> _explorePool = [];
    private string? _exploreGenre;
    private int _exploreShown;

    private sealed record GenreVm(string? Key, string Label, bool Active);

    /// <summary>Sección explorar dentro del flujo de LoadSectionAsync — devuelve filas vacías, el panel propio se encarga.</summary>
    private async Task<List<CatalogRow>> LoadExploreRowsAsync(CancellationToken ct)
    {
        await LoadExploreAsync(ct);
        return [];
    }

    private async Task LoadExploreAsync(CancellationToken ct)
    {
        _exploreActive = true;
        _exploreGenre = null;
        if (_searchIndex is not { Count: > 0 } && _columns is { Count: > 0 } cols)
            await BuildSearchIndexAsync(cols);
        _explorePool = _adultUnlocked
            ? _searchIndex ?? []
            : (_searchIndex ?? []).Where(item => !item.IsAdult).ToList();

        var genres = _explorePool
            .SelectMany(item => (ReadText(item.Data, "tags") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(tag => tag.Length is > 1 and < 30)
            .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .Select(group => group.Key)
            .Take(18)
            .ToList();
        RenderGenreChips(genres);
        ApplyExploreFilter(reset: true);
        ExplorePanel.Visibility = Visibility.Visible;
        Collections.Visibility = Visibility.Collapsed;
    }

    private void RenderGenreChips(List<string> genres)
    {
        var chips = new List<GenreVm> { new(null, "Todo", _exploreGenre == null) };
        chips.AddRange(genres.Select(g => new GenreVm(g, g, g.Equals(_exploreGenre, StringComparison.OrdinalIgnoreCase))));
        // La sección ADULTO del APK vive dentro de Explorar, detrás del PIN parental.
        if (_adultColumn != null)
            chips.Add(new GenreVm("__adult", "ADULTO +18", false));
        GenreChips.ItemsSource = chips;
    }

    private void ApplyExploreFilter(bool reset)
    {
        if (reset) _exploreShown = 0;
        var filtered = _exploreGenre == null ? _explorePool
            : _explorePool.Where(item => (ReadText(item.Data, "tags") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(_exploreGenre, StringComparer.OrdinalIgnoreCase)).ToList();
        _exploreShown = Math.Min(_exploreShown + ExplorePageSize, filtered.Count);
        var page = filtered.Take(_exploreShown).ToList();
        ExploreList.ItemsSource = null;
        ExploreList.ItemsSource = page;
        ExploreMore.Visibility = _exploreShown < filtered.Count ? Visibility.Visible : Visibility.Collapsed;
        SectionSummary.Text = $"{page.Count:N0} de {filtered.Count:N0} títulos";
    }

    private async void ExploreGenre_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GenreVm genre }) return;
        if (genre.Key == "__adult")
        {
            await ShowAdultSectionAsync();
            return;
        }
        if (genre.Key == _exploreGenre) return;
        _exploreGenre = genre.Key;
        if (GenreChips.ItemsSource is List<GenreVm> chips)
            GenreChips.ItemsSource = chips.Select(c => c with
            {
                Active = c.Key == null ? _exploreGenre == null
                                       : c.Key.Equals(_exploreGenre, StringComparison.OrdinalIgnoreCase)
            }).ToList();
        ApplyExploreFilter(reset: true);
        ContentScroll.ScrollToTop();
    }

    private void ExploreMore_Click(object sender, RoutedEventArgs e) => ApplyExploreFilter(reset: false);
}
