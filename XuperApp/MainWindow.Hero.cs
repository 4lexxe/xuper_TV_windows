using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XuperCore;

namespace XuperApp;

/// <summary>
/// Hero de la home (DESTACADOS): carrusel grande con los títulos más buscados
/// (columna masnew_search → fila "Busca popular" del APK), auto-rotación + flechas
/// + dots. La misma colección se inserta como primera fila "LO MÁS BUSCADO".
/// </summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _heroTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private List<CatalogItem> _heroItems = [];
    private int _heroIndex;
    private bool _heroPaused;
    private string _heroBadge = "TENDENCIA";

    private sealed record HeroDot(bool Active);

    /// <summary>
    /// Carrusel de cada sección: DESTACADOS usa "Busca popular" de masnew_search (top global,
    /// que además se antepone como fila LO MÁS BUSCADO); el resto usa su primera colección
    /// (la fila promocionada del APK) como TENDENCIA de la sección.
    /// </summary>
    private async Task LoadHeroAsync(List<CatalogRow> rows, bool featured, CancellationToken ct)
    {
        HeroPanel.Visibility = Visibility.Collapsed;
        _heroItems = [];
        if (featured) await LoadTopRankingAsync(rows, ct);
        else
        {
            _heroBadge = "TENDENCIA";
            _heroItems = rows.FirstOrDefault()?.Items
                .Where(item => item.ArtworkUrl != null).Take(8).ToList() ?? [];
        }
        if (_heroItems.Count > 0)
        {
            HeroBadge.Text = _heroBadge;
            HeroPanel.Visibility = Visibility.Visible;
            ShowHero(0);
        }
    }

    /// <summary>Carga "lo más buscado" y lo antepone como fila + alimenta el carrusel. Solo para DESTACADOS.</summary>
    private async Task LoadTopRankingAsync(List<CatalogRow> rows, CancellationToken ct)
    {
        if (_topColumn == null) return;
        try
        {
            _heroBadge = "LO MÁS BUSCADO";
            var response = await ActiveCatalog.GetNextColumnsAsync(_topColumn.Code, ct: ct);
            var ranking = (Data(response)?["recommendList"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault();
            if (ranking == null) return;
            var shelveId = ReadInt(ranking, "columnId") ?? ReadInt(ranking, "id") ?? 0;
            var assets = (ranking["assetList"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (assets.Count == 0 && shelveId > 0)
            {
                var shelve = await ActiveCatalog.GetShelveDataAsync(shelveId, "2", pageNum: 1, pageSize: 24,
                    numDisplay: 0, ct: ct);
                assets = (Data(shelve)?["assetList"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            }
            var items = assets.Select(asset => new CatalogItem(asset, isLive: false))
                .Where(item => item.ContentId is { Length: > 0 }).ToList();
            if (items.Count == 0) return;

            rows.Insert(0, new CatalogRow("LO MÁS BUSCADO", items, shelveId));
            _heroItems = items.Where(item => item.ArtworkUrl != null).Take(8).ToList();
        }
        catch (OperationCanceledException) { throw; }
        catch { } // el carrusel es un extra — la sección debe cargar igual
    }

    private void ShowHero(int index)
    {
        if (_heroItems.Count == 0) return;
        _heroIndex = ((index % _heroItems.Count) + _heroItems.Count) % _heroItems.Count;
        var item = _heroItems[_heroIndex];
        HeroTitle.Text = item.Name;
        var score = item.ScoreBadge;
        var genre = ReadText(item.Data, "tags") ?? "";
        HeroMeta.Text = string.Join("   ", new[] { score.Length > 0 ? $"★ {score}" : "", genre }.Where(s => s.Length > 0));
        HeroDots.ItemsSource = _heroItems.Select((_, i) => new HeroDot(i == _heroIndex)).ToList();
        _ = LoadHeroImageAsync(item);
    }

    private async Task LoadHeroImageAsync(CatalogItem item)
    {
        var uri = HeroArtUri(item.Data) ?? (item.ArtworkUrl is { } u ? new Uri(u) : null);
        if (uri == null) { HeroImage.Source = null; return; }
        var index = _heroIndex;
        try
        {
            var image = await ImageCache.GetAsync(uri, 1280);
            if (image != null && index == _heroIndex) HeroImage.Source = image;
        }
        catch { }
    }

    /// <summary>El póster más grande declarado (fileType/size) — el hero necesita landscape grande.</summary>
    private static Uri? HeroArtUri(JsonObject data)
    {
        if (data["posterList"] is not JsonArray posters) return null;
        Uri? best = null;
        var bestSize = 0L;
        foreach (var poster in posters.OfType<JsonObject>())
        {
            var size = ReadText(poster, "size") ?? "";
            var parts = size.Split('x');
            var pixels = parts.Length == 2 && long.TryParse(parts[0], out var w) && long.TryParse(parts[1], out var h)
                ? w * h : 0;
            if (pixels >= bestSize && Uri.TryCreate(ReadText(poster, "fileUrl"), UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https")
            {
                bestSize = pixels;
                best = uri;
            }
        }
        return best;
    }

    private void HeroTimer_Tick(object? sender, EventArgs e)
    {
        if (!_heroPaused && _heroItems.Count > 1 && HeroPanel.Visibility == Visibility.Visible)
            ShowHero(_heroIndex + 1);
    }

    private void Hero_MouseEnter(object sender, MouseEventArgs e) => _heroPaused = true;
    private void Hero_MouseLeave(object sender, MouseEventArgs e) => _heroPaused = false;
    private void HeroPrev_Click(object sender, RoutedEventArgs e) => ShowHero(_heroIndex - 1);
    private void HeroNext_Click(object sender, RoutedEventArgs e) => ShowHero(_heroIndex + 1);

    private async void Hero_Click(object sender, MouseButtonEventArgs e)
    {
        if (_heroItems.Count > 0) await OpenItemAsync(_heroItems[_heroIndex], HeroPanel);
    }

    private async void HeroPlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_heroItems.Count > 0) await OpenItemAsync(_heroItems[_heroIndex], HeroPanel);
    }

    /// <summary>Entrada "ADULTO +18" de Explorar: PIN → catálogo adulto como sección normal.</summary>
    private bool _adultViewActive;

    private async Task ShowAdultSectionAsync()
    {
        if (!await EnsureAdultAccessAsync() || _adultColumn == null) return;
        _sectionLoad?.Cancel();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _sectionLoad = load;
        ResetSectionView("ADULTOS +18", "Contenido para mayores de edad");
        _adultViewActive = true;
        ShowCatalogState("Cargando sección…", loading: true);
        try
        {
            var rows = await LoadVodRowsAsync(_adultColumn, load.Token);
            await LoadHeroAsync(rows, featured: false, load.Token);
            load.Token.ThrowIfCancellationRequested();
            _rows = rows;
            RenderCatalogRows();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (ResultException ex) when (IsSessionError(ex) && !load.IsCancellationRequested)
        {
            if (await TryAutoSessionAsync(load.Token)) await ShowAdultSectionAsync();
        }
        catch (Exception)
        {
            if (load.IsCancellationRequested) return;
            ShowCatalogState("No pudimos cargar la sección", "Podés volver a intentarlo.",
                CatalogAction.RetrySection);
        }
        finally
        {
            if (_sectionLoad == load) _sectionLoad = null;
        }
    }
}
