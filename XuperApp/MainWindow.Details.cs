using System.Globalization;
using System.IO;
using LibVLCSharp.Shared;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using XuperCore;

namespace XuperApp;

public partial class MainWindow
{
    private const double SynopsisPreviewHeight = 116;
    private static string FavoritesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC", "favorites.json");

    private CatalogItem? _detailItem;
    private long _detailDurationMs;
    private List<CatalogItem>? _episodes;
    private List<SeasonVm>? _seasons;
    private string? _currentSeasonId;
    private IInputElement? _detailSource;
    private CancellationTokenSource? _detailLoad;
    private Dictionary<string, SavedTitle>? _favorites;
    private bool _showingFavorites;
    private bool _synopsisExpanded;

    private async Task OpenItemAsync(CatalogItem item, IInputElement source)
    {
        if (item.IsLive)
        {
            await PlayItemAsync(item, source);
            return;
        }

        _detailLoad?.Cancel();
        _playLoad?.Cancel();
        if (_currentMedia != null) StopPlayback();
        if (DetailView.Visibility != Visibility.Visible)
        {
            _detailSource = source;
            _returnToSearch = SearchView.Visibility == Visibility.Visible;
            SearchView.Visibility = Visibility.Collapsed;
        }
        _detailItem = item;
        ImageCache.Prioritize();
        _detailDurationMs = ParseDuration(ReadText(item.Data, "duration"));
        CatalogView.Visibility = Visibility.Collapsed;
        if (ShelfView.Visibility == Visibility.Visible) ShelfView.Visibility = Visibility.Collapsed;
        DetailView.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
        RenderDetail(item, item.Data);
        BuildRecommendations(item);
        CloseDetail.Focus();

        if (item.ContentId is not { Length: > 0 } id || _catalog == null)
        {
            ShowDetailStatus(null);
            return;
        }

        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _detailLoad = load;
        ShowDetailStatus("Cargando la ficha completa…");
        try
        {
            JsonObject response;
            try
            {
                response = await ActiveCatalog.GetItemDataAsync(id, item.ItemType, load.Token);
            }
            catch (ResultException) when (!load.IsCancellationRequested)
            {
                // tipo erróneo (movie↔serie): reintentar con el otro
                response = await ActiveCatalog.GetItemDataAsync(id, item.ItemType == "0" ? "1" : "0", load.Token);
            }
            if (load.IsCancellationRequested) return;
            if (Data(response)?["assetData"] is JsonObject asset)
            {
                var assetDuration = ParseDuration(ReadText(asset, "duration"));
                if (assetDuration > 0) _detailDurationMs = assetDuration;
                RenderDetail(item, asset);
                BuildEpisodes(item, asset);
            }
            ShowDetailStatus(null);

            // autoplay del mini-player como el VodDetailsActivity del APK:
            // serie → E1 del simpleProgramList; movie/otro → el item directo
            var playable = _episodes?.FirstOrDefault() ?? (item.ItemType == "0" ? null : item);
            if (playable != null && _currentMedia == null &&
                (_playLoad == null || _playLoad.IsCancellationRequested))
                await PlayItemAsync(playable, DetailPlay, fullscreen: false);
        }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested)
                ShowDetailStatus(ex is ResultException result && IsSessionConflict(result)
                    ? SessionConflictHelp
                    : "La ficha completa no está disponible. Se muestran los datos del catálogo.");
        }
        finally
        {
            if (_detailLoad == load) _detailLoad = null;
        }
    }

    private int _detailArtworkLoad;

    private async Task LoadDetailArtworkAsync(string? url)
    {
        var load = ++_detailArtworkLoad;
        if (url == null) return;
        try
        {
            var image = await ImageCache.GetAsync(new Uri(url), 960);
            if (image == null || load != _detailArtworkLoad || DetailView.Visibility != Visibility.Visible) return;
            DetailArtwork.ImageSource = image;
            DetailBackdrop.ImageSource = image;
        }
        catch { }
    }

    private void RenderDetail(CatalogItem item, JsonObject asset)
    {
        var record = ReferenceEquals(asset, item.Data) ? item : new CatalogItem(asset, isLive: false);
        // lo que ya esté en memoria se muestra al instante; el arte grande llega async
        DetailArtwork.ImageSource = record.LoadedArtwork ?? item.LoadedArtwork;
        DetailBackdrop.ImageSource = DetailArtwork.ImageSource;
        _ = LoadDetailArtworkAsync(record.ArtworkUrl ?? item.ArtworkUrl);
        DetailTitle.Text = ReadText(asset, "name") ?? item.Name;
        DetailScore.Text = double.TryParse(asset["score"]?.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var score) && score > 0
            ? score.ToString("0.0", CultureInfo.InvariantCulture) : "";
        var alias = ReadText(asset, "alias");
        DetailMeta.Text = JoinPresent("  |  ",
            ReadText(asset, "originalCountry"), ReadText(asset, "releaseTime"),
            alias == DetailTitle.Text ? null : alias);
        var genres = (ReadText(asset, "tags") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        DetailGenres.ItemsSource = genres.Length > 0 ? genres : null;
        DetailGenreLine.Visibility = genres.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailCredits.Text = JoinPresent("\n", Credit("Director :", ReadText(asset, "director")),
            Credit("Actors :", ReadText(asset, "actorDisplay")));
        DetailSynopsis.Text = ReadText(asset, "description") ?? ReadText(item.Data, "description") ?? "";
        SetDetailTextVisibility(DetailMeta);
        SetDetailTextVisibility(DetailCredits);
        SetDetailTextVisibility(DetailSynopsis);
        _synopsisExpanded = false;
        _episodes = null;
        _seasons = null;
        _currentSeasonId = null;
        EpisodesPanel.Visibility = Visibility.Collapsed;
        EpisodesList.ItemsSource = null;
        SeasonsPanel.Visibility = Visibility.Collapsed;
        SeasonsList.ItemsSource = null;
        DetailSeasonBadge.Visibility = Visibility.Collapsed;
        ContinueButton.Visibility = Visibility.Collapsed;
        UpdateContinueButton();
        DetailSynopsis.MaxHeight = SynopsisPreviewHeight;
        MoreSynopsis.Content = "Leer más";
        UpdateSynopsisAction();
        DetailPlay.IsEnabled = item.ContentId is { Length: > 0 } && _catalog != null;
        UpdateFavoriteButton();
    }

    private static string? DisplayScore(JsonObject asset)
    {
        return double.TryParse(asset["score"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
            && score > 0 ? $"{score:0.0} / 10" : null;
    }

    private static string? Credit(string label, string? value) => string.IsNullOrWhiteSpace(value) ? null : $"{label} · {value}";

    private static string JoinPresent(string separator, params string?[] values) =>
        string.Join(separator, values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static void SetDetailTextVisibility(TextBlock text) =>
        text.Visibility = string.IsNullOrWhiteSpace(text.Text) ? Visibility.Collapsed : Visibility.Visible;

    private void BuildRecommendations(CatalogItem item)
    {
        var collection = _rows.FirstOrDefault(row => row.Items.Contains(item));
        var related = (collection?.Items ?? []).Concat(_rows.SelectMany(row => row.Items))
            .Where(candidate => !candidate.IsLive && candidate.ContentId is { Length: > 0 } && candidate.ContentId != item.ContentId)
            .DistinctBy(candidate => candidate.ContentId)
            .Take(18)
            .ToList();
        DetailCollections.ItemsSource = related.Count == 0 ? null : new[] { new CatalogRow("Quizás te guste", related) };
    }

    /// <summary>Construye la lista de episodios desde simpleProgramList de un container de serie.</summary>
    private void BuildEpisodes(CatalogItem item, JsonObject asset)
    {
        var programs = (asset["simpleProgramList"] as JsonArray)?.OfType<JsonObject>()
            .Where(program => ReadText(program, "contentId") is { Length: > 0 }).ToList() ?? [];
        if (programs.Count == 0) return;

        _episodes = BuildEpisodeItems(programs, item.ContentId ?? "", item.Name, item.ArtworkUrl);
        EpisodesList.ItemsSource = _episodes;
        // solo tiene sentido mostrar episodios en series con más de un capítulo:
        // una película con un solo "programa" no muestra el panel
        EpisodesPanel.Visibility = _episodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BuildSeasons(item, asset);
        MarkEpisodeProgress();
        UpdateContinueButton();
        if (_episodes.Count > 1) _ = WarmEpisodeStillsAsync(_episodes);
    }

    private static List<CatalogItem> BuildEpisodeItems(List<JsonObject> programs, string seriesContentId,
        string seriesName, string? poster) =>
        programs.Select((program, index) =>
        {
            var rawName = ReadText(program, "name") ?? $"{seriesName} · Episodio {index + 1}";
            // "Tulsa King T4_1" → si el nombre solo repite la serie, la card muestra "Episodio N"
            var cleaned = System.Text.RegularExpressions.Regex.Replace(rawName, @"[_ ]+\d{1,3}$", "").Trim();
            var display = cleaned.Length == 0 || cleaned.Equals(seriesName, StringComparison.OrdinalIgnoreCase)
                ? $"Episodio {index + 1}" : cleaned;
            return new CatalogItem(new JsonObject
            {
                ["contentId"] = ReadText(program, "contentId"),
                ["seriesContentId"] = seriesContentId,
                ["name"] = rawName,
                ["episodeTitle"] = display,
                ["posterUrl"] = poster,
                ["episodeLabel"] = ReadText(program, "seriesNumber") ?? (index + 1).ToString(),
                ["duration"] = ReadText(program, "duration"),
            }, isLive: false);
        }).ToList();

    /// <summary>
    /// Temporadas — assetData.sameSeasonSeriesList[{contentId,seasonNumber}] del APK:
    /// cada temporada es otro container con su propio getItemData.
    /// </summary>
    private void BuildSeasons(CatalogItem item, JsonObject asset)
    {
        var seasons = (asset["sameSeasonSeriesList"] as JsonArray)?.OfType<JsonObject>()
            .Select(s => (Id: ReadText(s, "contentId") ?? "",
                          Num: int.TryParse(s["seasonNumber"]?.ToString(), out var n) ? n : 0))
            .Where(s => s.Id.Length > 0)
            .OrderBy(s => s.Num)
            .ToList() ?? [];
        if (seasons.Count <= 1) return;

        _currentSeasonId = item.ContentId;
        RenderSeasonChips(seasons);
    }

    private sealed record SeasonVm(string ContentId, string Label, bool Active);

    private void RenderSeasonChips(List<(string Id, int Num)> seasons)
    {
        _seasons = seasons.Select(s => new SeasonVm(
            s.Id, s.Num > 0 ? $"T{s.Num}" : s.Id[..Math.Min(6, s.Id.Length)],
            s.Id == _currentSeasonId)).ToList();
        SeasonsList.ItemsSource = _seasons;
        SeasonsPanel.Visibility = Visibility.Visible;
        var active = _seasons.FirstOrDefault(s => s.Active);
        if (active != null)
        {
            DetailSeasonText.Text = active.Label;
            DetailSeasonBadge.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Marca en cada card el episodio que se está viendo y su barra de progreso.</summary>
    private void MarkEpisodeProgress()
    {
        if (_episodes == null) return;
        var season = _seasons?.FirstOrDefault(s => s.Active)?.Label;
        // prioridad: el episodio sonando ahora; si no, el último con progreso guardado
        var playingEp = _playingItem != null && _episodes.Contains(_playingItem) ? _playingItem : null;
        var lastSeenId = playingEp?.ContentId
            ?? (_detailItem?.ContentId is { Length: > 0 } sid ? WatchProgress.ForSeries(sid)?.Id : null);
        if (lastSeenId == null || _episodes.All(e => e.ContentId != lastSeenId))
            lastSeenId = _episodes
                .FirstOrDefault(e => e.ContentId != null && WatchProgress.Get(e.ContentId) != null)
                ?.ContentId;
        foreach (var ep in _episodes)
        {
            var saved = ep.ContentId is { } id ? WatchProgress.Get(id) : null;
            var frac = saved is { } p && p.Dur > 0 ? p.Pos / (double)p.Dur : 0;
            if (ep == playingEp)
                ep.SetWatch(JoinPresent(" ", "▶", season,
                    ep.EpisodeLabel is { Length: > 0 } l ? $"E{l}" : null),
                    Math.Max(frac, 0.02), watching: true);
            else if (saved != null)
                ep.SetWatch(JoinPresent(" ", season,
                    ep.EpisodeLabel is { Length: > 0 } l ? $"E{l}" : null),
                    frac, watching: ep.ContentId == lastSeenId);
            else
                ep.SetWatch(null, 0);
        }
    }

    private CatalogItem? _continueItem;
    private long _continueMs;

    /// <summary>Pill "Continuar · T4 E3 · 23:45" — retoma donde quedó la última reproducción.</summary>
    private void UpdateContinueButton()
    {
        _continueItem = null;
        _continueMs = 0;
        ContinueButton.Visibility = Visibility.Collapsed;
        var item = _detailItem;
        if (item?.ContentId is not { Length: > 0 } id) return;

        if (item.ItemType == "0")   // serie → último episodio visto
        {
            if (WatchProgress.ForSeries(id) is not { } seen) return;
            _continueItem = _episodes?.FirstOrDefault(e => e.ContentId == seen.Id)
                ?? new CatalogItem(new JsonObject
                {
                    ["contentId"] = seen.Id,
                    ["seriesContentId"] = id,
                    ["name"] = item.Name,
                }, isLive: false);
            _continueMs = seen.Pos;
            var where = JoinPresent(" ", seen.Season,
                seen.Ep is { Length: > 0 } ep ? $"E{ep}" : null);
            ContinueText.Text = $"Continuar{(where.Length > 0 ? $" · {where}" : "")} · {FormatTime(seen.Pos)}";
        }
        else if (WatchProgress.Get(id) is { } p)   // película
        {
            _continueItem = item;
            _continueMs = p.Pos;
            ContinueText.Text = $"Continuar · {FormatTime(p.Pos)}";
        }
        else return;
        ContinueButton.Visibility = Visibility.Visible;
    }

    private async void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (_continueItem == null) return;
        _detailLoad?.Cancel();
        ShowDetailStatus(null);
        await PlayItemAsync(_continueItem, ContinueButton, resumeMs: _continueMs);
    }

    /// <summary>
    /// Fotogramas reales por episodio: el portal no trae stills — se resuelve cada
    /// episodio y se captura un frame con la libVLC auxiliar (máx. 12 por ficha).
    /// </summary>
    private async Task WarmEpisodeStillsAsync(List<CatalogItem> episodes)
    {
        EpisodeThumbs.EnsureInit();
        var ct = _detailLoad?.Token ?? _lifetime.Token;
        List<CdnEntry> cdns;
        try { cdns = await GetCdnsAsync(); }
        catch (Exception ex) { EpisodeThumbs.Log($"cdns FAIL {ex.Message}"); return; }
        foreach (var ep in episodes.Take(12))
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(_episodes, episodes)) return;
            var id = ep.ContentId;
            if (id == null) continue;
            try
            {
                var cached = EpisodeThumbs.LoadCached(id);
                if (cached != null) { ep.SetStill(cached); continue; }
                var vod = await ResolveVodItemAsync(ep.Data, cdns, ct);
                if (vod == null) { EpisodeThumbs.Log($"no vod {id}"); continue; }
                // fotograma de la mitad del episodio (Position = offset de bytes ≈ 50%)
                var path = await EpisodeThumbs.CaptureAsync(vod.Url, id, ct, 0.5);
                if (path != null && EpisodeThumbs.LoadCached(id) is { } img)
                    ep.SetStill(img);
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
    }

    /// <summary>Cambia de temporada: getItemData del container de esa temporada → sus episodios.</summary>
    private async void Season_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SeasonVm season } || season.ContentId == _currentSeasonId
            || _catalog == null || _detailItem == null)
            return;

        _playLoad?.Cancel();
        if (_miniMode) StopPlayback();
        _currentSeasonId = season.ContentId;
        if (_seasons != null)
            SeasonsList.ItemsSource = _seasons = _seasons
                .Select(s => s with { Active = s.ContentId == season.ContentId }).ToList();
        ShowDetailStatus("Cargando temporada…");
        try
        {
            var response = await ActiveCatalog.GetItemDataAsync(season.ContentId, "0", _lifetime.Token);
            if (Data(response)?["assetData"] is JsonObject asset)
            {
                var programs = (asset["simpleProgramList"] as JsonArray)?.OfType<JsonObject>()
                    .Where(p => ReadText(p, "contentId") is { Length: > 0 }).ToList() ?? [];
                _episodes = BuildEpisodeItems(programs, season.ContentId,
                    ReadText(asset, "name") ?? _detailItem.Name, _detailItem.ArtworkUrl);
                EpisodesList.ItemsSource = _episodes;
                EpisodesPanel.Visibility = _episodes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                MarkEpisodeProgress();
                if (_episodes.Count > 1) _ = WarmEpisodeStillsAsync(_episodes);
            }
            ShowDetailStatus(null);
        }
        catch (Exception)
        {
            ShowDetailStatus("No se pudo cargar la temporada.");
        }
    }

    private async void Episode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CatalogItem episode } element)
            await PlayItemAsync(episode, element, fullscreen: false);
    }

    private void ShowDetailStatus(string? text)
    {
        DetailStatus.Text = text;
        DetailStatus.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MoreSynopsis_Click(object sender, RoutedEventArgs e)
    {
        _synopsisExpanded = !_synopsisExpanded;
        DetailSynopsis.MaxHeight = _synopsisExpanded ? double.PositiveInfinity : SynopsisPreviewHeight;
        MoreSynopsis.Content = _synopsisExpanded ? "Leer menos" : "Leer más";
    }

    private void DetailSynopsis_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSynopsisAction();

    private void UpdateSynopsisAction() =>
        MoreSynopsis.Visibility = _synopsisExpanded || DetailSynopsis.ActualHeight >= SynopsisPreviewHeight - 1
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>"Pantalla completa" — si el mini ya corre, expande; si no, reproduce a fullscreen.</summary>
    private async void DetailPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_miniMode)
        {
            ExpandToFullscreen();
            return;
        }
        var item = _episodes?.FirstOrDefault() ?? _detailItem;
        if (item == null) return;
        _detailLoad?.Cancel();
        ShowDetailStatus(null);
        await PlayItemAsync(item, DetailPlay);
    }

    private void ExpandMini_Click(object sender, RoutedEventArgs e) => ExpandToFullscreen();

    private void CloseDetail_Click(object sender, RoutedEventArgs e) => ReturnFromDetail();

    private void ReturnFromDetail()
    {
        _detailLoad?.Cancel();
        _playLoad?.Cancel();
        if (_miniMode) StopPlayback();
        _detailItem = null;
        DetailView.Visibility = Visibility.Collapsed;
        DetailCollections.ItemsSource = null;
        DetailArtwork.ImageSource = null;
        if (_shelfActive) ShelfView.Visibility = Visibility.Visible;
        CatalogView.Visibility = _returnToSearch ? Visibility.Collapsed : Visibility.Visible;
        SearchView.Visibility = _returnToSearch ? Visibility.Visible : Visibility.Collapsed;
        if (_showingFavorites) DisplayFavorites();
        if (_showingHistory) DisplayHistory();
        if (_returnToSearch && _showingFavorites) RenderSearchResults();
        _returnToSearch = false;
        if (_detailSource != null) Keyboard.Focus(_detailSource);
        _detailSource = null;
    }

    private void OpenFavorites_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingColumns) return;
        _sectionLoad?.Cancel();
        _showingFavorites = true;
        ColumnsList.SelectedItem = null;
        ResetSectionView("Favoritos", "");
        DisplayFavorites();
    }

    private void DisplayFavorites()
    {
        try
        {
            var items = GetFavorites().Select(entry => new CatalogItem(new JsonObject
            {
                ["contentId"] = entry.Key,
                ["name"] = entry.Value.Name,
                ["posterUrl"] = entry.Value.PosterUrl,
                ["posterList"] = entry.Value.PortraitUrl is { } portrait
                    ? new JsonArray(new JsonObject { ["fileUrl"] = portrait, ["size"] = "262x370" })
                    : null,
            }, isLive: false)).ToList();
            _rows = items.Count == 0 ? [] : [new CatalogRow("Tu lista", items)];
            SearchFrame.IsEnabled = items.Count > 0;
            RenderCatalogRows();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowCatalogState("No pudimos abrir tus favoritos", "Revisá el acceso a los archivos locales de la aplicación.");
        }
    }

    private Dictionary<string, SavedTitle> GetFavorites()
    {
        return _favorites ??= File.Exists(FavoritesPath)
            ? JsonSerializer.Deserialize<Dictionary<string, SavedTitle>>(File.ReadAllText(FavoritesPath)) ?? []
            : [];
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (_detailItem is not { ContentId: { Length: > 0 } id } item) return;
        try
        {
            var next = new Dictionary<string, SavedTitle>(GetFavorites());
            if (!next.Remove(id)) next[id] = new SavedTitle(item.Name, item.ArtworkUrl, item.PortraitUrl);
            Directory.CreateDirectory(Path.GetDirectoryName(FavoritesPath)!);
            WriteTextAtomically(FavoritesPath, JsonSerializer.Serialize(next));
            _favorites = next;
            UpdateFavoriteButton();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowDetailStatus("No se pudo guardar el cambio en tus favoritos.");
        }
    }

    private void UpdateFavoriteButton()
    {
        var id = _detailItem?.ContentId;
        FavoriteButton.IsEnabled = !string.IsNullOrEmpty(id);
        FavoriteButton.Content = "Guardar en favoritos";
        if (string.IsNullOrEmpty(id)) return;

        try
        {
            if (GetFavorites().ContainsKey(id)) FavoriteButton.Content = "Quitar de favoritos";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FavoriteButton.IsEnabled = false;
        }
    }

    private sealed record SavedTitle(string Name, string? PosterUrl, string? PortraitUrl = null);
}
