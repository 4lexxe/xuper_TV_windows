using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using XuperCore;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace XuperApp;

public partial class MainWindow : Window
{
    private Catalog? _catalog;
    private Catalog ActiveCatalog => _catalog ?? throw new InvalidOperationException("Falta una sesión de catálogo.");
    private readonly StreamResolver _resolver = new();
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _player;
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<CatalogRow> _rows = [];
    private CancellationTokenSource? _sectionLoad;
    private CancellationTokenSource? _playLoad;
    private Task _playerStop = Task.CompletedTask;
    private Task<List<CdnEntry>>? _cdnLoad;
    private IInputElement? _playbackSource;
    private CatalogAction _catalogAction;
    private bool _loadingColumns;
    private bool _seeking;

    public MainWindow()
    {
        InitializeComponent();
        PlayerOverlay.Children.Remove(VideoView);

        Core.Initialize();
        // --ts-seek-percent: los .ts del portal no tienen índice — seek por fracción de
        // bytes (Range HTTP) en vez del PCR-seek, que no funciona sobre red.
        _vlc = new LibVLC("--network-caching=1500", "--no-video-title-show", "--ts-seek-percent");
        _player = new MediaPlayer(_vlc);
        _player.Buffering += OnPlayerBuffering;
        _player.Playing += (_, _) => QueuePlayerUpdate(UpdatePauseButton);
        _player.Paused += (_, _) => QueuePlayerUpdate(UpdatePauseButton);
        _player.EndReached += (_, _) => QueuePlayerUpdate(() => FinishPlayback(VLCState.Ended));
        _player.EncounteredError += (_, _) => QueuePlayerUpdate(() => FinishPlayback(VLCState.Error));

        SearchFrame.IsEnabled = false;
        Loaded += MainWindow_Loaded;
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        ClockText.Text = DateTime.Now.ToString("HH:mm");
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        clock.Tick += (_, _) => ClockText.Text = DateTime.Now.ToString("HH:mm");
        clock.Start();

        ImageCache.PruneInBackground();
        _searchDebounce.Tick += SearchDebounce_Tick;
        _heroTimer.Tick += HeroTimer_Tick;
        _heroTimer.Start();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e) => await LoadColumnsAsync();

    private async void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsFullPlayerVisible && HandlePlayerKey(e))
        {
            ShowPlayerHud();
        }
        else if (e.Key == Key.Escape && IsFullPlayerVisible)
        {
            if (_fullscreen) ToggleFullscreen();
            else ExitPlayerSurface();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _playLoad != null)
        {
            _playLoad.Cancel();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && DetailView.Visibility == Visibility.Visible)
        {
            ReturnFromDetail();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ShelfView.Visibility == Visibility.Visible)
        {
            CloseShelf();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchView.IsVisible)
        {
            CloseCatalogSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && LibrarySearch.IsKeyboardFocusWithin && LibrarySearch.Text.Length > 0)
        {
            LibrarySearch.Clear();
            e.Handled = true;
        }
        else if (LibraryView.IsVisible && LibraryView.IsEnabled && e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LibrarySearch.Focus();
            LibrarySearch.SelectAll();
            e.Handled = true;
        }
        else if ((SearchView.IsVisible || CatalogView.IsVisible && CatalogView.IsEnabled) && e.Key == Key.F &&
                 Keyboard.Modifiers == ModifierKeys.Control && SearchFrame.IsEnabled)
        {
            OpenCatalogSearch();
            e.Handled = true;
        }
        else if (CatalogView.IsVisible && CatalogView.IsEnabled && e.Key == Key.F5)
        {
            e.Handled = true;
            _catalog?.InvalidateNextColumns();
            await LoadColumnsAsync();
        }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        _catalog?.InvalidateNextColumns();
        await LoadColumnsAsync();
    }

    private async Task LoadColumnsAsync(bool allowAutoSession = true)
    {
        if (_loadingColumns) return;

        _loadingColumns = true;
        _sectionLoad?.Cancel();
        _showingFavorites = false;
        ColumnsList.IsEnabled = false;
        ReloadButton.IsEnabled = false;
        ResetSectionView("Explorar", "Cargando las secciones del catálogo");
        SetCatalogStatus("Conectando…");
        ShowCatalogState("Cargando catálogo…", loading: true);

        ColItem? nextColumn = null;
        var previous = ColumnsList.SelectedItem as ColItem;
        try
        {
            if (!await EnsureSessionAsync(_lifetime.Token))
                throw new SessionFileException(new System.IO.InvalidDataException("No se pudo activar la sesión."));
            ReloadSession();
            var response = await ActiveCatalog.GetColumnContentsAsync(ct: _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            var columns = (Data(response)?["childColumnList"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(column => new ColItem(column))
                .Where(column => column.Code.Length > 0 && column.Name.Length > 0)
                .ToList();

            // El rail replica el APK: ADULTOS va dentro de EXPLORAR tras el PIN,
            // TOP BÚSQUEDAS alimenta el carrusel "LO TOP" de la home.
            _adultColumn = columns.Find(column => column.Code == "masnew_adult");
            _topColumn = columns.Find(column => column.Code == "masnew_search");
            var rail = columns
                .Where(column => column.Code is not ("masnew_adult" or "masnew_search"))
                .ToList();

            ColumnsList.ItemsSource = rail;
            _columns = columns;
            nextColumn = rail.Find(column => column.Code == previous?.Code)
                ?? rail.Find(column => column.Code == "masnew_featured")
                ?? rail.FirstOrDefault();
            ColumnsList.SelectedItem = nextColumn;
            if (nextColumn == null)
            {
                SetCatalogStatus("Catálogo vacío");
                SectionSummary.Text = "El catálogo no devolvió secciones";
                ShowCatalogState("Todavía no hay secciones", "Podés actualizar el catálogo para volver a comprobarlo.",
                    CatalogAction.Reload);
            }
            else
            {
                SetCatalogStatus("Catálogo disponible", ready: true);
                _ = WarmUpCdnAsync();
                _ = Task.Run(() => BuildSearchIndexAsync(columns));
                StartNoticePolling();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (ResultException ex) when (IsSessionError(ex) && !_lifetime.IsCancellationRequested)
        {
            if (allowAutoSession && await TryAutoSessionAsync(_lifetime.Token))
            {
                _loadingColumns = false;
                ColumnsList.IsEnabled = true;
                ReloadButton.IsEnabled = true;
                await LoadColumnsAsync(allowAutoSession: false);
                return;
            }
            ShowSessionProblem("Sesión abierta en otro dispositivo", SessionConflictHelp);
        }
        catch (SessionFileException)
        {
            ShowSessionProblem("Hace falta una sesión válida", "Cargá un archivo de sesión vigente compatible con Xuper PC.");
        }
        catch (Exception)
        {
            if (_lifetime.IsCancellationRequested) return;
            SetCatalogStatus("Catálogo no disponible");
            SectionSummary.Text = "No se pudieron cargar las secciones";
            ShowCatalogState("No pudimos abrir el catálogo",
                "Comprobá tu conexión y volvé a intentarlo.", CatalogAction.Reload);
        }
        finally
        {
            _loadingColumns = false;
            ColumnsList.IsEnabled = true;
            ReloadButton.IsEnabled = true;
        }

        if (nextColumn != null && !_lifetime.IsCancellationRequested)
            await LoadSectionAsync(nextColumn);
    }

    private void SetCatalogStatus(string text, bool ready = false)
    {
        StatusText.Text = text;
        StatusDot.Fill = (Brush)FindResource(ready ? "Accent" : "Muted");
    }

    private void ResetSectionView(string title, string summary)
    {
        ImageCache.Prioritize();
        _rows = [];
        _exploreActive = false;
        _adultViewActive = false;
        _heroItems = [];
        HeroPanel.Visibility = Visibility.Collapsed;
        ExplorePanel.Visibility = Visibility.Collapsed;
        ExploreList.ItemsSource = null;
        Collections.Visibility = Visibility.Visible;
        Collections.ItemsSource = null;
        SearchFrame.IsEnabled = false;
        SearchBox.Clear();
        SectionTitle.Text = title;
        SectionSummary.Text = summary;
        ContentScroll.ScrollToTop();
        PlaybackNotice.Visibility = Visibility.Collapsed;
    }

    private async void ColumnsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingColumns && ColumnsList.SelectedItem is ColItem column)
        {
            _showingFavorites = false;
            _showingHistory = false;
            await LoadSectionAsync(column);
        }
    }

    /// <summary>Re-click en la sección ya seleccionada — vuelve de la vista ADULTOS a EXPLORAR.</summary>
    private async void ColumnsList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_adultViewActive && ColumnsList.SelectedItem is ColItem column)
            await LoadSectionAsync(column);
    }

    private async Task LoadSectionAsync(ColItem column)
    {
        _sectionLoad?.Cancel();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _sectionLoad = load;
        ResetSectionView(column.Name, "Cargando el contenido de esta sección");
        ShowCatalogState("Cargando sección…", loading: true);

        try
        {
            var rows = column.IsLive
                ? await LoadLiveRowsAsync(column, load.Token)
                : column.IsExplore
                    ? await LoadExploreRowsAsync(load.Token)
                    : await LoadVodRowsAsync(column, load.Token);
            if (!column.IsLive && !column.IsExplore)
                await LoadHeroAsync(rows, column.Code == "masnew_featured", load.Token);
            load.Token.ThrowIfCancellationRequested();
            _rows = rows;
            SearchFrame.IsEnabled = rows.Count > 0 || _searchIndex is { Count: > 0 };
            RenderCatalogRows();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (ResultException ex) when (IsSessionError(ex) && !load.IsCancellationRequested)
        {
            if (await TryAutoSessionAsync(load.Token))
            {
                await LoadColumnsAsync(allowAutoSession: false);
                return;
            }
            ShowSessionProblem("Sesión abierta en otro dispositivo", SessionConflictHelp);
        }
        catch (Exception)
        {
            if (load.IsCancellationRequested) return;
            SectionSummary.Text = "El contenido de esta sección no está disponible";
            ShowCatalogState("No pudimos cargar la sección", "Podés volver a intentarlo o elegir otra sección.",
                CatalogAction.RetrySection);
        }
        finally
        {
            if (_sectionLoad == load) _sectionLoad = null;
        }
    }

    private async Task<List<CatalogRow>> LoadVodRowsAsync(ColItem column, CancellationToken ct)
    {
        var response = await ActiveCatalog.GetNextColumnsAsync(column.Code, ct: ct);
        var rows = new List<CatalogRow>();
        foreach (var row in (Data(response)?["recommendList"] as JsonArray ?? []).OfType<JsonObject>())
            AddRow(rows, ReadText(row, "name") ?? "Colección", row["assetList"] as JsonArray, isLive: false,
                 shelveId: ReadInt(row, "columnId") ?? ReadInt(row, "id") ?? 0);
        return rows;
    }

    private static int? ReadInt(JsonObject node, string key) =>
        node[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private async Task<List<CatalogRow>> LoadLiveRowsAsync(ColItem column, CancellationToken ct)
    {
        var response = await ActiveCatalog.GetColumnContentsAsync(column.Id, ct: ct);
        var rows = new List<CatalogRow>();
        var loaded = false;
        Exception? failure = null;
        foreach (var child in (Data(response)?["childColumnList"] as JsonArray ?? []).OfType<JsonObject>())
        {
            ct.ThrowIfCancellationRequested();
            if (child["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id) || id == 0) continue;
            try
            {
                var result = await ActiveCatalog.GetLiveDataByColumnAsync(id, ct: ct);
                AddRow(rows, ReadText(child, "name") ?? "Canales", Data(result)?["channelList"] as JsonArray, isLive: true);
                loaded = true;
            }
            catch (ResultException ex) when (IsSessionConflict(ex))
            {
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failure = ex;
            }
        }
        if (!loaded && failure != null) throw new InvalidOperationException("No se pudieron cargar los canales.", failure);
        return rows;
    }

    private static void AddRow(List<CatalogRow> rows, string title, JsonArray? items, bool isLive,
        int shelveId = 0)
    {
        if (items == null) return;
        var cards = items.OfType<JsonObject>().Select(item => new CatalogItem(item, isLive)).ToList();
        if (cards.Count > 0) rows.Add(new CatalogRow(title, cards, shelveId));
    }

    private List<CatalogItem>? _searchIndex;
    private List<ColItem>? _columns;
    private ColItem? _adultColumn;
    private ColItem? _topColumn;

    /// <summary>Indexa el catálogo completo en background para la búsqueda global.
    /// Fase 1: caché en disco (instantáneo). Fase 2: assetList visible de cada fila.
    /// Fase 3: getShelveData — 1 página por colección + colecciones "de catálogo" (All/Todos/Recentes/≥8000) completas.</summary>
    private async Task BuildSearchIndexAsync(List<ColItem> columns)
    {
        var index = new Dictionary<string, CatalogItem>();
        LoadSearchIndexCache(index);
        PublishSearchIndex(index);

        var shelveRows = new List<(int Id, string Name, bool Adult)>();
        var seenRows = new HashSet<int>();
        try
        {
            foreach (var column in columns.Where(c => !c.IsLive))
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                var adult = column.Code.Equals("masnew_adult", StringComparison.OrdinalIgnoreCase);
                JsonObject response;
                try
                {
                    response = await ActiveCatalog.GetNextColumnsAsync(column.Code, ct: _lifetime.Token);
                }
                catch (OperationCanceledException) { throw; }
                catch { continue; } // columna caída no aborta el índice global
                var data = Data(response);
                foreach (var listKey in new[] { "recommendList", "childColumnList" })
                foreach (var row in (data?[listKey] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if ((ReadInt(row, "columnId") ?? ReadInt(row, "id") ?? 0) is { } shelveId && shelveId > 0
                        && seenRows.Add(shelveId))
                        shelveRows.Add((shelveId, ReadText(row, "name") ?? "", adult));
                    foreach (var asset in (row["assetList"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (adult) asset["restricted"] = "1";
                        var item = new CatalogItem(asset, isLive: false);
                        if (item.ContentId is { Length: > 0 } id) AddToIndex(index, id, item);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { } // índice parcial igualmente usable
        PublishSearchIndex(index);

        await DeepSearchIndexAsync(shelveRows, index);
    }

    private static readonly System.Text.RegularExpressions.Regex FullCollectionName =
        new(@"(?i)\b(all|todos?|todas?|recentes|recientes|últimas?|latest|todo)\b",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Colecciones catalogables: getShelveData página a página (máx. 4 en paralelo).</summary>
    private async Task DeepSearchIndexAsync(List<(int Id, string Name, bool Adult)> shelveRows,
        Dictionary<string, CatalogItem> index)
    {
        var additions = new System.Collections.Concurrent.ConcurrentQueue<(string Id, CatalogItem Item)>();
        var bigRows = new System.Collections.Concurrent.ConcurrentQueue<(int Id, long Total, bool Adult)>();

        async Task FetchRowPages((int Id, long Total, bool Adult) row, int firstPage, CancellationToken ct)
        {
            // El portal corta en el item 10.000 (portal100081) — más de 100 páginas no existe.
            var pages = (int)Math.Min((row.Total + 99) / 100, 100);
            var resume = _indexProgress.GetValueOrDefault(row.Id, 0);
            for (var page = Math.Max(firstPage, resume + 1); page <= pages; page++)
            {
                ct.ThrowIfCancellationRequested();
                JsonObject? resp = null;
                var hitCap = false;
                for (var attempt = 0; attempt < 3 && resp == null; attempt++)
                {
                    try
                    {
                        resp = await ActiveCatalog.GetShelveDataAsync(row.Id, "2", pageNum: page,
                            pageSize: 100, numDisplay: 0, ct: ct);
                    }
                    catch (ResultException ex) when (ex.ReturnCode == "portal100081")
                    {
                        hitCap = true;
                        break; // límite server-side — el resto de la colección es inalcanzable
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        // Una página que falla no mata la colección — reintenta y sigue.
                        if (attempt < 2) await Task.Delay(400, ct);
                    }
                }
                if (hitCap) break;
                if (resp == null) continue;
                var assets = (Data(resp)?["assetList"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (assets.Count == 0) break;
                _indexProgress[row.Id] = page;
                foreach (var asset in assets)
                {
                    var item = new CatalogItem(SlimAsset(asset, row.Adult), isLive: false);
                    if (item.ContentId is { Length: > 0 } id) additions.Enqueue((id, item));
                }
            }
        }

        try
        {
            // probe: 1 página por fila → cubre colecciones chicas y revela assetListTotalSize
            await Parallel.ForEachAsync(shelveRows, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4, CancellationToken = _lifetime.Token,
            }, async (row, ct) =>
            {
                try
                {
                    var resp = await ActiveCatalog.GetShelveDataAsync(row.Id, "2", pageNum: 1, pageSize: 100,
                        numDisplay: 0, ct: ct);
                    var data = Data(resp);
                    var total = data?["assetListTotalSize"] is JsonValue t && t.TryGetValue<long>(out var n) ? n : 0;
                    foreach (var asset in (data?["assetList"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var item = new CatalogItem(SlimAsset(asset, row.Adult), isLive: false);
                        if (item.ContentId is { Length: > 0 } id) additions.Enqueue((id, item));
                    }
                    // Toda colección >100 items se pagina completa (cap 10K por fila en el server) —
                    // género/año/etc. son las que cubren lo que "All" deja afuera del cap.
                    if (total > 100)
                        bigRows.Enqueue((row.Id, total, row.Adult));
                }
                catch (OperationCanceledException) { throw; }
                catch { } // fila caída no aborta el índice
            });

            DrainAdditions(index, additions);
            PublishSearchIndex(index);

            // deep: colecciones en paralelo — las chicas primero: las de género/año
            // completan rápido y son las que traen los títulos que faltan en "All".
            var big = bigRows.DistinctBy(r => r.Id).OrderBy(r => r.Total).ToList();
            await Parallel.ForEachAsync(big, new ParallelOptions
            {
                MaxDegreeOfParallelism = 6, CancellationToken = _lifetime.Token,
            }, async (row, ct) =>
            {
                try { await FetchRowPages(row, 2, ct); }
                catch (OperationCanceledException) { throw; }
                catch { }
                // fila completada → persistir progreso (throttle: mínimo cada 45s)
                lock (_indexSaveGate)
                {
                    if ((DateTime.UtcNow - _lastIndexSave).TotalSeconds >= 45)
                    {
                        _lastIndexSave = DateTime.UtcNow;
                        DrainAdditions(index, additions);
                        SaveSearchIndexCache(index);
                    }
                }
            });

            DrainAdditions(index, additions);
            PublishSearchIndex(index);
            SaveSearchIndexCache(index);
        }
        catch (OperationCanceledException)
        {
            DrainAdditions(index, additions);
            PublishSearchIndex(index);
            SaveSearchIndexCache(index); // lo indexado hasta ahora sirve para la próxima sesión
        }
        catch { }
    }

    private void DrainAdditions(Dictionary<string, CatalogItem> index,
        System.Collections.Concurrent.ConcurrentQueue<(string Id, CatalogItem Item)> additions)
    {
        while (additions.TryDequeue(out var add)) AddToIndex(index, add.Id, add.Item);
    }

    /// <summary>
    /// Id set de contenido +18: cualquier item que alguna vez llegó por la columna
    /// masnew_adult queda marcado — el mismo contentId puede aparecer en colecciones
    /// normales sin flag, y un overwrite posterior no debe "desmarcarlo".
    /// </summary>
    private readonly HashSet<string> _adultIds = new(StringComparer.Ordinal);
    /// <summary>Páginas completadas por shelveId — el deep index retoma donde quedó.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _indexProgress = new();
    private readonly object _indexSaveGate = new();
    private DateTime _lastIndexSave = DateTime.MinValue;

    private void AddToIndex(Dictionary<string, CatalogItem> index, string id, CatalogItem item)
    {
        if (item.IsAdult) { lock (_adultIds) _adultIds.Add(id); index[id] = item; return; }
        bool knownAdult;
        lock (_adultIds) knownAdult = _adultIds.Contains(id);
        if (knownAdult)
        {
            item.Data["restricted"] = "1";
            index[id] = new CatalogItem(item.Data, isLive: false);
            return;
        }
        index[id] = item;
    }

    /// <summary>Versión recortada del asset — el índice profundo puede llegar a ~100K items.</summary>
    private static readonly string[] SlimKeys =
    {
        "contentId", "name", "alias", "actorDisplay", "type", "programType", "score",
        "posterUrl", "restricted", "volumnCount", "episodeLabel", "seriesContentId",
    };

    private static JsonObject SlimAsset(JsonObject asset, bool adult = false)
    {
        var slim = new JsonObject();
        foreach (var key in SlimKeys)
            if (asset[key] is { } v) slim[key] = v.DeepClone();
        if (adult) slim["restricted"] = "1";
        foreach (var pair in asset)
            if (pair.Key.Contains("subtitle", StringComparison.OrdinalIgnoreCase) && pair.Value != null)
                slim[pair.Key] = pair.Value.DeepClone();
        if (asset["posterList"] is JsonArray { Count: > 0 } posters)
        {
            // arte apaisado + póster vertical: la búsqueda muestra el vertical, que pesa mucho menos
            var kept = new JsonArray();
            if (CatalogItem.PickPoster(posters, portrait: true) is { } icon) kept.Add(icon.DeepClone());
            kept.Add((CatalogItem.PickPoster(posters, portrait: false) ?? posters[^1]!).DeepClone());
            slim["posterList"] = kept;
        }
        return slim;
    }

    private void PublishSearchIndex(Dictionary<string, CatalogItem> index)
    {
        _searchIndex = index.Values.ToList();
        if (_lifetime.IsCancellationRequested) return;
        if (Dispatcher.CheckAccess())
        {
            UpdateSearchHint();
            if (SearchView.Visibility == Visibility.Visible && _searchShown.Count == 0) RenderSearchResults();
        }
        else
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_lifetime.IsCancellationRequested) return;
                    UpdateSearchHint();
                    if (SearchView.Visibility == Visibility.Visible && _searchShown.Count == 0) RenderSearchResults();
                });
            }
            catch { } // dispatcher muerto al cerrar la app
    }

    private static string SearchIndexPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC", "search_index_v2.json");

    private void LoadSearchIndexCache(Dictionary<string, CatalogItem> index)
    {
        try
        {
            if (!File.Exists(SearchIndexPath)) return;
            var root = JsonNode.Parse(File.ReadAllText(SearchIndexPath)) as JsonObject;
            foreach (var idNode in (root?["adults"] as JsonArray ?? []).OfType<JsonValue>())
                if (idNode.TryGetValue<string>(out var adultId)) _adultIds.Add(adultId);
            // v1 no guardaba el póster vertical: se conservan los títulos (la búsqueda sigue
            // funcionando) pero se ignora el progreso para que se vuelvan a paginar con él.
            var current = root?["v"] is JsonValue version && version.TryGetValue<int>(out var v) && v >= 2;
            foreach (var progress in (current ? root?["progress"] as JsonObject : null) ?? new JsonObject())
                if (int.TryParse(progress.Key, out var rowId) && progress.Value is JsonValue page
                    && page.TryGetValue<int>(out var done))
                    _indexProgress[rowId] = done;
            foreach (var asset in (root?["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var item = new CatalogItem(asset, isLive: false);
                if (item.ContentId is { Length: > 0 } id) AddToIndex(index, id, item);
            }
        }
        catch { }
    }

    private void SaveSearchIndexCache(Dictionary<string, CatalogItem> index)
    {
        try
        {
            var arr = new JsonArray();
            foreach (var item in index.Values) arr.Add(item.Data.DeepClone());
            var adults = new JsonArray();
            lock (_adultIds) foreach (var id in _adultIds) adults.Add(id);
            var progress = new JsonObject();
            foreach (var kv in _indexProgress) progress[kv.Key.ToString()] = kv.Value;
            var root = new JsonObject { ["v"] = 2, ["items"] = arr, ["adults"] = adults, ["progress"] = progress };
            Directory.CreateDirectory(Path.GetDirectoryName(SearchIndexPath)!);
            WriteTextAtomically(SearchIndexPath, root.ToJsonString());
        }
        catch { }
    }

    private void RenderCatalogRows()
    {
        ExplorePanel.Visibility = _exploreActive ? Visibility.Visible : Visibility.Collapsed;
        Collections.Visibility = _exploreActive ? Visibility.Collapsed : Visibility.Visible;
        if (_exploreActive)
        {
            CatalogState.Visibility = Visibility.Collapsed;
            return;
        }
        Collections.ItemsSource = _rows;
        ContentScroll.ScrollToTop();

        if (_rows.Count == 0)
        {
            SectionSummary.Text = "0 contenidos";
            if (_showingFavorites)
                ShowCatalogState("Todavía no tenés favoritos", "Guardá títulos desde su ficha para encontrarlos acá.");
            else
                ShowCatalogState("Esta sección está vacía", "Elegí otra sección o actualizá el catálogo.");
            return;
        }

        CatalogState.Visibility = Visibility.Collapsed;
        var count = _rows.Sum(row => row.Items.Count);
        SectionSummary.Text = $"{CountLabel(count, "contenido", "contenidos")} · {CountLabel(_rows.Count, "colección", "colecciones")}";
    }

    private static bool Matches(string value, string query) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(value, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private static string CountLabel(int count, string singular, string plural) =>
        $"{count:N0} {(count == 1 ? singular : plural)}";

    private void ShowCatalogState(string title, string detail = "", CatalogAction action = CatalogAction.None,
        bool loading = false, bool showSessionAction = false)
    {
        _catalogAction = action;
        CatalogState.Visibility = Visibility.Visible;
        StateTitle.Text = title;
        StateDetail.Text = detail;
        StateDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CatalogProgress.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        StateAction.Visibility = action == CatalogAction.None ? Visibility.Collapsed : Visibility.Visible;
        StateAction.Content = "Reintentar";
        SessionAction.Visibility = showSessionAction ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StateAction_Click(object sender, RoutedEventArgs e)
    {
        switch (_catalogAction)
        {
            case CatalogAction.Reload:
                await LoadColumnsAsync();
                break;
            case CatalogAction.RetrySection when ColumnsList.SelectedItem is ColItem column:
                await LoadSectionAsync(column);
                break;
        }
    }

    private void ScrollCardsLeft_Click(object sender, RoutedEventArgs e) => ScrollCards(sender, -1);
    private void ScrollCardsRight_Click(object sender, RoutedEventArgs e) => ScrollCards(sender, 1);

    private void Cards_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ListBox { TemplatedParent: ContentPresenter presenter } ||
            presenter.ContentTemplate is not { } template || e.OriginalSource is not ScrollViewer scroll) return;

        if (template.FindName("PreviousCards", presenter) is Button previous)
            previous.IsEnabled = scroll.HorizontalOffset > 0.5;
        if (template.FindName("NextCards", presenter) is Button next)
            next.IsEnabled = scroll.ScrollableWidth - scroll.HorizontalOffset > 0.5;
    }

    private static ScrollViewer? CardScroller(ListBox list) =>
        list.Template.FindName("ItemsScroll", list) as ScrollViewer;

    private static void ScrollCards(object sender, int direction)
    {
        if (sender is Button { Tag: ListBox list } && CardScroller(list) is { } scroll)
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + direction * Math.Max(220, scroll.ViewportWidth - 110));
    }

    private void Cards_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scroll = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? CardScroller((ListBox)sender) : null;
        if (scroll != null)
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
        else
        {
            var parent = DetailView.IsVisible ? DetailScroll : ContentScroll;
            parent.ScrollToVerticalOffset(parent.VerticalOffset - e.Delta);
        }
        e.Handled = true;
    }

    private async void Card_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { Content: CatalogItem item } card && card.IsMouseOver)
            await OpenItemAsync(item, card);
    }

    private async void Card_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || sender is not ListBoxItem { Content: CatalogItem item } card) return;
        e.Handled = true;
        if (!e.IsRepeat) await OpenItemAsync(item, card);
    }

    private Task<List<CdnEntry>> GetCdnsAsync()
    {
        if (_cdnLoad == null || _cdnLoad.IsFaulted || _cdnLoad.IsCanceled ||
            (_cdnLoad.IsCompletedSuccessfully && _cdnLoad.Result.Count == 0))
            _cdnLoad = ActiveCatalog.GetSlbInfoAsync(_lifetime.Token);
        return _cdnLoad;
    }

    private async Task WarmUpCdnAsync()
    {
        try { await GetCdnsAsync(); }
        catch { }
    }

    private async Task PlayItemAsync(CatalogItem item, IInputElement source, bool fullscreen = true,
        long resumeMs = 0, bool fromRoom = false, CancellationToken roomToken = default)
    {
        if (!fromRoom && (IsFullPlayerVisible || IsRoomGuest)) return;

        _playLoad?.Cancel();
        if (_currentMedia != null) StopPlayback();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, roomToken);
        _playLoad = load;
        _playbackSource = source;
        PlaybackNotice.Visibility = Visibility.Collapsed;
        if (fullscreen)
        {
            PlaybackLoadingText.Text = $"Preparando {item.Name}…";
            PlaybackLoading.Visibility = Visibility.Visible;
            CatalogView.IsEnabled = false;
            DetailView.IsEnabled = false;
            SearchView.IsEnabled = false;
            PlaybackLoading.Focus();
        }
        else
        {
            DetailVideoHost.Visibility = Visibility.Visible;
            DetailVideoLoading.Visibility = Visibility.Visible;
        }
        try
        {
            var cdns = await GetCdnsAsync().WaitAsync(load.Token);
            if (item.IsLive)
            {
                var live = await ResolveLiveItemAsync(item.Data, cdns, load.Token);
                load.Token.ThrowIfCancellationRequested();
                if (live == null)
                {
                    if (!fullscreen) DetailVideoHost.Visibility = Visibility.Collapsed;
                    ShowPlaybackNotice("Este canal no está disponible para reproducir en la app de escritorio.");
                    return;
                }
                await StartPlaybackAsync(live.Value.Url, item.Name, load.Token, item.Artwork,
                    mini: !fullscreen, live: true, referer: live.Value.Referer);
            }
            else
            {
                var vod = await ResolveVodItemAsync(item.Data, cdns, load.Token);
                load.Token.ThrowIfCancellationRequested();
                if (vod == null)
                {
                    if (!fullscreen) DetailVideoHost.Visibility = Visibility.Collapsed;
                    ShowPlaybackNotice("El video no está disponible en este momento.");
                    return;
                }
                var duration = vod.DurationMs;
                if (duration <= 0) duration = ReferenceEquals(item, _detailItem) ? _detailDurationMs
                    : ParseDuration(ReadText(item.Data, "duration"));
                await StartPlaybackAsync(vod.Url, item.Name, load.Token, item.Artwork, mini: !fullscreen,
                    subs: vod.Subs, knownDurationMs: duration, startMs: resumeMs);
                _playingItem = item;
                if (HostsWatchRoom)
                {
                    _roomMediaVersion++;
                    PublishWatchRoomState();
                }
                MarkEpisodeProgress();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (ResultException ex) when (IsSessionConflict(ex) && !load.IsCancellationRequested)
        {
            ShowPlaybackNotice(SessionConflictHelp);
        }
        catch (Exception)
        {
            if (!load.IsCancellationRequested)
                ShowPlaybackNotice("No se pudo iniciar la reproducción. Volvé a intentarlo.");
        }
        finally
        {
            if (ReferenceEquals(_playLoad, load))
            {
                _playLoad = null;
                PlaybackLoading.Visibility = Visibility.Collapsed;
                DetailVideoLoading.Visibility = Visibility.Collapsed;
                if (!_lifetime.IsCancellationRequested && !IsFullPlayerVisible)
                {
                    if (_currentMedia == null) DetailVideoHost.Visibility = Visibility.Collapsed;
                    RestoreCatalogFocus();
                }
            }
        }
    }

    private async Task<(string Url, string? Referer)?> ResolveLiveItemAsync(JsonObject item, List<CdnEntry> cdns, CancellationToken ct)
    {
        var playCode = ReadText(FirstObject(item["liveAddressList"]), "playCode") ?? ReadText(item, "channelCode");
        if (playCode != null)
        {
            var hit = await _resolver.ResolveLiveAsync(cdns, playCode, quality: "", ct: ct);
            if (hit.HasValue) return (hit.Value.Url, null);
        }
        // El live propietario es P2P (no reproducible en PC): se intenta el stream público FTA.
        var name = ReadText(item, "name") ?? ReadText(item, "channelName");
        return name == null ? null : await PublicStreams.ResolveAsync(name, ct);
    }

    private sealed record VodStream(string Url, List<(string Lang, string Url)> Subs, long DurationMs);

    private async Task<VodStream?> ResolveVodItemAsync(JsonObject item, List<CdnEntry> cdns, CancellationToken ct)
    {
        var contentId = ReadText(item, "contentId");
        if (contentId == null) return null;
        var response = await ActiveCatalog.StartPlayVodAsync(contentId,
            seriesContentId: ReadText(item, "seriesContentId") ?? "", ct: ct);
        var episode = FirstObject(Data(response)?["episodeList"]);
        var total = FirstObject(episode?["totalMovieList"]);
        var movie = FirstObject(total?["movieList"]);
        var mediaCode = ReadText(movie, "contentId");
        if (mediaCode == null) return null;
        var hit = await _resolver.ResolveVodAsync(cdns, mediaCode, ct: ct);
        if (hit == null) return null;
        var subs = new List<(string, string)>();
        foreach (var sub in (episode?["subtitleList"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var lang = ReadText(sub, "language") ?? "";
            if (ReadText(FirstObject(sub["file"]), "url") is { Length: > 0 } subUrl)
                subs.Add((lang, subUrl));
        }
        var duration = ParseDuration(ReadText(movie, "duration"));
        if (duration <= 0) duration = ParseDuration(ReadText(total, "duration"));
        if (duration <= 0) duration = ParseDuration(ReadText(episode, "duration"));
        return new VodStream(hit.Value.Url, subs, duration);
    }

    private bool _miniMode;
    private CatalogItem? _playingItem;
    private long _pendingResumeMs;
    private int _progressSaveTicks;
    private long _playStartedAt;
    private bool IsFullPlayerVisible => !_miniMode && PlayerOverlay.Visibility == Visibility.Visible;
    private Media? _currentMedia;
    private long _lastReadBytes;
    private DispatcherTimer? _hudTimer;
    private Point? _lastPlayerPointer;

    private long _knownDurationMs;

    /// <summary>"HH:MM:SS" / "MM:SS" del asset → ms (los .ts no reportan Length hasta que VLC prueba).</summary>
    private static long ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var parts = value.Split(':');
        if (parts.Length < 2 || parts.Length > 3) return 0;
        if (!int.TryParse(parts[^1], out var seconds) || seconds is < 0 or >= 60) return 0;
        if (!int.TryParse(parts[^2], out var minutes) || minutes is < 0 or >= 2_880) return 0;
        var hours = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[0], out hours) || hours is < 0 or >= 48 || minutes >= 60))
            return 0;
        return (hours * 3_600L + minutes * 60L + seconds) * 1_000;
    }

    private async Task StartPlaybackAsync(string url, string title, CancellationToken cancellationToken,
        ImageSource? thumb = null, bool mini = false,
        IReadOnlyList<(string Lang, string Url)>? subs = null, long knownDurationMs = 0, bool live = false,
        string? referer = null, long startMs = 0)
    {
        await _playerStop.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        PlayerTitle.Text = title;
        PlayerThumb.ImageSource = thumb;
        TimeElapsed.Text = "00:00";
        _livePlayback = live;
        _knownDurationMs = knownDurationMs;
        _estimatedDurationMs = 0;
        ResetDurationSample();
        UpdateDurationLabel(0);
        ResetPlayerLoading(opening: true);
        SpeedText.Text = "";
        SeekBar.IsEnabled = BackTenButton.IsEnabled = ForwardTenButton.IsEnabled = false;
        SeekBar.Value = 0;
        _seeking = false;
        _pendingResumeMs = startMs;
        _progressSaveTicks = 0;
        _playStartedAt = Environment.TickCount64;
        UpdatePauseButton();
        LibraryView.IsEnabled = false;
        SearchView.IsEnabled = false;
        _lastReadBytes = 0;
        try
        {
            ShowPlayerSurface(mini);
            _currentMedia = new Media(_vlc, url, FromType.FromLocation);
            try
            {
                File.AppendAllText(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "XuperPC", "play.log"), $"{DateTime.Now:HH:mm:ss.fff} play {title} {url}\n");
            }
            catch { }
            if (referer != null) _currentMedia.AddOption($":http-referrer={referer}");
            ConfigureMediaTracks(_currentMedia, url, subs);
            if (!_player.Play(_currentMedia)) throw new InvalidOperationException("VLC no pudo iniciar el video.");
            DetailTracks.IsEnabled = DetailResolution.IsEnabled = DetailPictureFormat.IsEnabled = true;
            StartProgressTimer();
            if (!mini) PlayerInputRoot.Focus();
        }
        catch
        {
            StopPlayback();
            throw;
        }
    }

    /// <summary>Expande el mini-player del detalle a pantalla completa (VodPlayerWindow → fullscreen).</summary>
    private void ExpandToFullscreen()
    {
        if (!_miniMode) return;
        ShowPlayerSurface(mini: false);
        PlayerInputRoot.Focus();
    }

    private void ShowPlayerSurface(bool mini)
    {
        _miniMode = mini;
        DetailVideoHost.LayoutUpdated -= DetailVideoHost_LayoutUpdated;
        PlayerOverlay.Background = mini ? null : Brushes.Black;
        DetailVideoHost.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        ExpandMiniButton.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        if (mini)
        {
            HideFullPlayerControls();
            VideoView.HorizontalAlignment = HorizontalAlignment.Left;
            VideoView.VerticalAlignment = VerticalAlignment.Top;
            DetailVideoHost.UpdateLayout();
            UpdateMiniPlayerBounds();
            DetailVideoHost.LayoutUpdated += DetailVideoHost_LayoutUpdated;
        }
        else
        {
            VideoView.HorizontalAlignment = HorizontalAlignment.Stretch;
            VideoView.VerticalAlignment = VerticalAlignment.Stretch;
            VideoView.Margin = default;
            VideoView.Width = VideoView.Height = double.NaN;
            VideoView.Visibility = Visibility.Visible;
            PlayerInputRoot.Visibility = Visibility.Visible;
        }
        if (!PlayerOverlay.Children.Contains(VideoView)) PlayerOverlay.Children.Add(VideoView);
        PlayerOverlay.Visibility = Visibility.Visible;
        // VLC conserva la salida de video con la que inició la reproducción.
        if (VideoView.MediaPlayer == null)
        {
            VideoView.UpdateLayout();
            VideoView.MediaPlayer = _player;
        }
        if (!mini) ShowPlayerHud();
    }

    private void DetailVideoHost_LayoutUpdated(object? sender, EventArgs e) => UpdateMiniPlayerBounds();

    private void UpdateMiniPlayerBounds()
    {
        var visible = false;
        if (DetailVideoHost.IsVisible && DetailVideoHost.ActualWidth > 0 && DetailVideoHost.ActualHeight > 0)
        {
            var bounds = DetailVideoHost.TransformToVisual(PlayerOverlay).TransformBounds(new Rect(DetailVideoHost.RenderSize));
            var viewport = DetailScroll.TransformToVisual(PlayerOverlay).TransformBounds(new Rect(DetailScroll.RenderSize));
            VideoView.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
            VideoView.Width = bounds.Width;
            VideoView.Height = bounds.Height;
            // La ventana nativa no se recorta con el ScrollViewer de la ficha.
            viewport.Inflate(0.5, 0.5);
            visible = viewport.Contains(bounds);
        }
        VideoView.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        PlayerInputRoot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideFullPlayerControls()
    {
        _hudTimer?.Stop();
        _lastPlayerPointer = null;
        _seeking = false;
        if (PlayerInputRoot.IsMouseCaptureWithin) Mouse.Capture(null);
        PlayerHud.Visibility = Visibility.Collapsed;
        if (_playerMenu != null) _playerMenu.IsOpen = false;
    }

    private void HidePlayerSurface()
    {
        PlayerOverlay.Visibility = Visibility.Collapsed;
        DetailVideoHost.LayoutUpdated -= DetailVideoHost_LayoutUpdated;
        HideFullPlayerControls();
        PlayerInputRoot.Visibility = Visibility.Collapsed;
        VideoView.MediaPlayer = null;
        // El HUD de VLC se oculta cuando la vista nativa se descarga del árbol visual.
        PlayerOverlay.Children.Remove(VideoView);
    }

    private void ShowPlayerHud()
    {
        if (!IsFullPlayerVisible) return;
        PlayerHud.Visibility = Visibility.Visible;
        if (_hudTimer == null)
        {
            _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _hudTimer.Tick += HudTimer_Tick;
        }
        _hudTimer.Stop();
        _hudTimer.Start();
    }

    private void HudTimer_Tick(object? sender, EventArgs e)
    {
        _hudTimer?.Stop();
        if (!IsFullPlayerVisible) return;
        if (_player.State != VLCState.Playing || PlayerLoading.IsVisible) return;
        if (PlayerTimeline.IsMouseOver || PlayerTransport.IsMouseOver || ClosePlayer.IsMouseOver ||
            _seeking || _playerMenu?.IsOpen == true)
        {
            _hudTimer?.Start();
            return;
        }
        if (PlayerHud.IsKeyboardFocusWithin) PlayerInputRoot.Focus();
        PlayerHud.Visibility = Visibility.Collapsed;
    }

    private void PlayerOverlay_MouseMove(object sender, MouseEventArgs e)
    {
        if (!IsFullPlayerVisible) return;
        var position = e.GetPosition(PlayerInputRoot);
        // Los cambios de layout también generan MouseMove aunque el puntero siga quieto.
        if (position == _lastPlayerPointer) return;
        _lastPlayerPointer = position;
        ShowPlayerHud();
    }

    private void PlayerOverlay_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsFullPlayerVisible || e.OriginalSource != PlayerInputRoot) return;
        PlayerInputRoot.Focus();
        if (PlayerHud.IsVisible) TogglePause();
        else ShowPlayerHud();
    }

    private void SeekBy(long deltaMs)
    {
        var length = PlaybackDurationMs(_player.Length);
        if (length <= 0) return;
        // Position también admite MPEG-TS sin índice, donde set_time puede fallar.
        var current = _seekTargetTime ?? Math.Max(0, _player.Time);
        SeekTo((current + deltaMs) / (double)length * SeekBar.Maximum);
    }

    /// <summary>Teclas del HUD del player (como el control remoto del APK). true = consumida.</summary>
    private bool HandlePlayerKey(KeyEventArgs e)
    {
        if (e.OriginalSource is Button && e.Key is (Key.Enter or Key.Space)) return false;
        if (e.OriginalSource is Slider && e.Key is (Key.Up or Key.Down or Key.Left or Key.Right)) return false;
        switch (e.Key)
        {
            case Key.Enter or Key.Tab when !PlayerHud.IsVisible:
                ShowPlayerHud();
                ClosePlayer.Focus();
                break;
            case Key.Left:
                SeekBy(-10_000);
                break;
            case Key.Right:
                SeekBy(10_000);
                break;
            case Key.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 10);
                break;
            case Key.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 10);
                break;
            case Key.Enter:
            case Key.Space:
                if (!e.IsRepeat) TogglePause();
                break;
            case Key.M:
                if (!e.IsRepeat) ToggleMute();
                break;
            case Key.F:
                if (!e.IsRepeat) ToggleFullscreen();
                break;
            default:
                return false;
        }
        e.Handled = true;
        return true;
    }

    private DispatcherTimer? _progressTimer;

    private void StartProgressTimer()
    {
        _progressTimer?.Stop();
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _progressTimer.Tick += (_, _) =>
        {
            var time = _player.Time;
            var position = _player.Position; // -1 si el demux no la reporta
            var vlcLength = _player.Length;
            if (!_livePlayback && vlcLength <= 0 && _knownDurationMs <= 0 && !_seeking
                && _seekStartedAt == null && !_buffering && _player.IsPlaying)
                ObserveDuration(time, position);
            var length = PlaybackDurationMs(vlcLength);
            // reanudar "seguir viendo": los .ts no aceptan set_time — Position sí
            if (_pendingResumeMs > 0 && _player.IsPlaying && !_waitingForPlayback && length > 0 && time > 500)
            {
                var fraction = Math.Clamp((float)(_pendingResumeMs / (double)length), 0f, 0.98f);
                BeginSeek(fraction, (long)(length * (double)fraction));
            }
            if (!_livePlayback && _seekStartedAt == null && _playingItem?.ContentId is { } watched && time > 15_000
                && length > 0 && ++_progressSaveTicks >= 20)
            {
                _progressSaveTicks = 0;
                WatchProgress.Update(watched, time, length, _playingItem.SeriesContentId,
                    _playingItem.EpisodeLabel, CurrentSeasonLabel(),
                    _playingItem.Name, _playingItem.ArtworkUrl, _playingItem.PortraitUrl);
            }
            if (!_seeking && _seekStartedAt == null) TimeElapsed.Text = FormatTime(time);
            UpdateDurationLabel(vlcLength);
            // En TS sin índice Position (offset de bytes) funciona aunque Length y
            // IsSeekable reporten falso — se habilita con cualquier referencia válida.
            var seekable = !_livePlayback && (position >= 0 || length > 0);
            SeekBar.IsEnabled = seekable && !IsRoomGuest;
            BackTenButton.IsEnabled = ForwardTenButton.IsEnabled = SeekBar.IsEnabled && length > 0;
            if (!_seeking && _seekStartedAt == null && seekable)
            {
                _updatingSeek = true;
                SeekBar.Value = position >= 0 ? Math.Clamp(position * 1000, 0, 1000)
                    : Math.Clamp((double)time / length * 1000, 0, 1000);
                _updatingSeek = false;
            }
            try
            {
                var statistics = _currentMedia?.Statistics;
                UpdatePlaybackActivity(statistics);
                var read = (long)(statistics?.ReadBytes ?? 0);
                if (read > _lastReadBytes && _lastReadBytes > 0)
                    SpeedText.Text = FormatSpeed((ulong)(read - _lastReadBytes) * 2); // tick de 500ms → B/s
                _lastReadBytes = read;
            }
            catch { }
        };
        _progressTimer.Start();
    }

    private static string FormatSpeed(ulong bytesPerSec) => bytesPerSec switch
    {
        >= 950_000 => $"{bytesPerSec / 1e6:0.0}MB/S",
        >= 950 => $"{bytesPerSec / 1e3:0}KB/S",
        _ => $"{bytesPerSec}B/S",
    };

    private static string FormatTime(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.Hours > 0 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
                              : $"{span.Minutes:00}:{span.Seconds:00}";
    }

    // Arrastrar el control: se previsualiza el tiempo y se salta al soltar.
    private void SeekBar_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        _seeking = true;

    private void SeekBar_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        var commit = _seeking && !e.Canceled && SeekBar.IsEnabled;
        _seeking = false;
        if (commit) SeekTo(SeekBar.Value);
    }

    private void SeekBar_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_player == null || _updatingSeek || !SeekBar.IsEnabled) return;
        // Un clic en cualquier punto de la barra (o las flechas) salta en el acto. Antes dependía
        // de que la barra ya tuviera el foco, y por eso el primer clic no hacía nada.
        if (!_seeking)
        {
            SeekTo(e.NewValue);
            return;
        }
        var length = PlaybackDurationMs(_player.Length);
        if (length > 0) TimeElapsed.Text = FormatTime((long)(length * (e.NewValue / SeekBar.Maximum)));
    }

    /// <summary>Burbuja con el minuto al que se saltaría, bajo el cursor.</summary>
    private void SeekBar_MouseMove(object sender, MouseEventArgs e)
    {
        const double thumb = 18;
        var length = PlaybackDurationMs(_player.Length);
        if (!SeekBar.IsEnabled || length <= 0 || SeekBar.ActualWidth <= thumb)
        {
            SeekHover.Visibility = Visibility.Collapsed;
            return;
        }
        var x = e.GetPosition(SeekBar).X;
        var fraction = Math.Clamp((x - thumb / 2) / (SeekBar.ActualWidth - thumb), 0, 1);
        SeekHoverText.Text = FormatTime((long)(length * fraction));
        SeekHoverShift.X = Math.Clamp(x - SeekHover.Width / 2, 0, SeekBar.ActualWidth - SeekHover.Width);
        SeekHover.Visibility = Visibility.Visible;
    }

    private void SeekBar_MouseLeave(object sender, MouseEventArgs e) => SeekHover.Visibility = Visibility.Collapsed;

    private void SeekTo(double value)
    {
        if (IsRoomGuest || _livePlayback ||
            _player.State is not (VLCState.Playing or VLCState.Paused or VLCState.Buffering)) return;
        var position = (float)(Math.Clamp(value, SeekBar.Minimum, SeekBar.Maximum) / SeekBar.Maximum);
        var length = PlaybackDurationMs(_player.Length);
        BeginSeek(position, length > 0 ? (long)(length * (double)position) : null);
    }

    private void BeginSeek(float position, long? targetTime)
    {
        _pendingResumeMs = 0;
        _seekStartedAt = Environment.TickCount64;
        _seekTargetTime = targetTime;
        _framesAtSeek = _presentedFrames;
        ResetDurationSample();
        UpdatePlayerLoading();
        _player.Position = position;
        if (HostsWatchRoom)
        {
            _roomSeekVersion++;
            PublishWatchRoomState();
        }
    }

    private void FinishPlayback(VLCState state)
    {
        if (_lifetime.IsCancellationRequested
            || PlayerOverlay.Visibility != Visibility.Visible
            || _player.State != state)
            return;

        // episodio terminado → siguiente (mismo modo). Solo si reprodujo ≥45s reales:
        // un stream que "termina" al instante no encadena episodios en falso
        var next = !IsRoomGuest && state == VLCState.Ended && Environment.TickCount64 - _playStartedAt > 45_000
            ? NextEpisode() : null;
        var wasMini = _miniMode;
        StopPlayback();
        if (next != null)
        {
            _ = PlayItemAsync(next, DetailPlay, fullscreen: !wasMini);
            return;
        }
        if (state == VLCState.Error)
            ShowPlaybackNotice("Se interrumpió la reproducción. Podés volver a abrir el contenido.");
    }

    private CatalogItem? NextEpisode()
    {
        if (_playingItem?.SeriesContentId == null || _episodes == null) return null;
        var index = _episodes.IndexOf(_playingItem);
        return index >= 0 && index + 1 < _episodes.Count ? _episodes[index + 1] : null;
    }

    private string? CurrentSeasonLabel() =>
        _seasons?.FirstOrDefault(s => s.Active)?.Label;

    private void StopPlayback()
    {
        _progressTimer?.Stop();
        if (_currentMedia != null && !_livePlayback && _seekStartedAt == null &&
            _playingItem?.ContentId is { } finished)
            WatchProgress.Update(finished, Math.Max(0, _player.Time), PlaybackDurationMs(_player.Length),
                _playingItem.SeriesContentId, _playingItem.EpisodeLabel, CurrentSeasonLabel(),
                _playingItem.Name, _playingItem.ArtworkUrl, _playingItem.PortraitUrl);
        WatchProgress.Flush();
        _pendingResumeMs = 0;
        _playingItem = null;
        ResetPlayerLoading(opening: false);
        HidePlayerSurface();
        RetirePlayback();
        if (_fullscreen) ToggleFullscreen();
        DetailVideoHost.Visibility = Visibility.Collapsed;
        _miniMode = false;
        DetailTracks.IsEnabled = DetailResolution.IsEnabled = DetailPictureFormat.IsEnabled = false;
        RestoreCatalogFocus();
        UpdateContinueButton();
        MarkEpisodeProgress();
        PublishWatchRoomState();
    }

    private void RetirePlayback()
    {
        var media = _currentMedia;
        _currentMedia = null;
        if (media == null) return;

        // Stop espera a los hilos nativos. WPF debe seguir procesando los mensajes
        // de la ventana de video hasta que VLC termine de cerrarla.
        _playerStop = Task.Run(() =>
        {
            try { _player.Stop(); }
            finally { media.Dispose(); }
        });
    }

    private void RestoreCatalogFocus()
    {
        LibraryView.IsEnabled = true;
        SearchView.IsEnabled = true;
        CatalogView.IsEnabled = true;
        DetailView.IsEnabled = true;
        if (_playbackSource != null) Keyboard.Focus(_playbackSource);
        _playbackSource = null;
    }

    /// <summary>EXIT del HUD: si la ficha sigue abierta, vuelve al mini-player (como el APK); si no, corta.</summary>
    private void ClosePlayer_Click(object sender, RoutedEventArgs e) => ExitPlayerSurface();

    private void ExitPlayerSurface()
    {
        if (IsRoomGuest)
        {
            WatchRoom_Click(this, new RoutedEventArgs());
            return;
        }
        if (_miniMode || DetailView.Visibility != Visibility.Visible || _currentMedia == null ||
            _player.State is VLCState.Stopped or VLCState.Ended or VLCState.Error)
        {
            StopPlayback();
            return;
        }
        ShowPlayerSurface(mini: true);
        if (_fullscreen) ToggleFullscreen();
        RestoreCatalogFocus();
        DetailPlay.Focus();
    }

    private void UpdatePauseButton()
    {
        if (_lifetime.IsCancellationRequested) return;
        var paused = _player.State == VLCState.Paused;
        var label = paused ? "Reanudar" : "Pausar";
        PlayPauseGlyph.Text = paused ? "\uE768" : "\uE769";
        PlayPauseButton.IsEnabled = !IsRoomGuest && (paused || _player.CanPause);
        SetControlLabel(PlayPauseButton, label, "Espacio");
        if (IsFullPlayerVisible) ShowPlayerHud();
        if (_player.State == VLCState.Playing) ApplyVolume();
        PublishWatchRoomState();
    }

    private void ShowPlaybackNotice(string text)
    {
        if (SearchView.Visibility == Visibility.Visible)
        {
            SearchStatus.Text = text;
            return;
        }
        if (LibraryView.Visibility == Visibility.Visible)
        {
            LibraryFeedback.Text = text;
            return;
        }
        if (DetailView.Visibility == Visibility.Visible)
        {
            ShowDetailStatus(text);
            DetailScroll.ScrollToTop();
            return;
        }
        PlaybackNoticeText.Text = text;
        PlaybackNotice.Visibility = Visibility.Visible;
    }

    private void DismissPlaybackNotice_Click(object sender, RoutedEventArgs e) =>
        PlaybackNotice.Visibility = Visibility.Collapsed;

    protected override void OnClosed(EventArgs e)
    {
        LeaveWatchRoom(stopGuest: false);
        _lifetime.Cancel();
        _hudTimer?.Stop();
        _progressTimer?.Stop();
        DetailVideoHost.LayoutUpdated -= DetailVideoHost_LayoutUpdated;
        VideoView.MediaPlayer = null;
        RetirePlayback();
        _ = _playerStop.ContinueWith(_ =>
        {
            _player.Dispose();
            _vlc.Dispose();
        }, TaskScheduler.Default);
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private static JsonObject? Data(JsonObject response) => response["data"] as JsonObject;
    private static JsonObject? FirstObject(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
    private static string? ReadText(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private enum CatalogAction { None, Reload, RetrySection }

    private sealed record CatalogRow(string Title, IReadOnlyList<CatalogItem> Items, int ShelveId = 0)
    {
        public bool HasShelve => ShelveId > 0;
    }

    private sealed class CatalogItem(JsonObject data, bool isLive)
        : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        // VOD: póster vertical como el APK (icon 262×370). Canales: logo apaisado.
        public int CardWidth { get; } = isLive ? 300 : 190;
        public int CardHeight { get; } = isLive ? 169 : 268;

        private readonly Uri? _artworkUri = GetArtworkUri(data);
        private readonly Uri? _portraitUri = PickPoster(data["posterList"] as JsonArray, portrait: true) is { } icon
            ? WebUri(ReadText(icon, "fileUrl")) : null;
        private BitmapSource? _artwork;
        private BitmapSource? _poster;

        public JsonObject Data { get; } = data;
        public bool IsLive { get; } = isLive;
        /// <summary>Contenido +18 — se inyecta restricted="1" al indexar la columna masnew_adult.</summary>
        public bool IsAdult { get; } = ReadText(data, "restricted") == "1";
        public string? ContentId => ReadText(Data, "contentId");
        /// <summary>type del asset para getItemData: "0" serie (container), "1" película.</summary>
        public string ItemType
        {
            get
            {
                if (ReadText(Data, "type") is { Length: > 0 } t) return t;
                var pt = ReadText(Data, "programType");
                return pt != null && !pt.Equals("movie", StringComparison.OrdinalIgnoreCase) ? "0" : "1";
            }
        }
        /// <summary>Presente solo en episodios construidos a partir de simpleProgramList.</summary>
        public string? SeriesContentId => ReadText(Data, "seriesContentId");
        /// <summary>Número de episodio para los chips de la ficha de serie.</summary>
        public string EpisodeLabel => ReadText(Data, "episodeLabel") ?? "";
        /// <summary>Título mostrado en la tarjeta de episodio ("Episodio N" si el portal solo da "Serie T4_1").</summary>
        public string EpisodeTitle => ReadText(Data, "episodeTitle") ?? Name;
        private BitmapSource? _still;
        /// <summary>Imagen de la tarjeta de episodio: fotograma real del video si ya se capturó, si no el arte de la serie.</summary>
        public ImageSource? EpisodeArt => _still ?? Artwork;
        public void SetStill(BitmapSource still)
        {
            _still = still;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(EpisodeArt)));
        }
        private double _watchFraction;
        /// <summary>Progreso "seguir viendo" de este episodio 0-100.</summary>
        public double WatchPercent { get; private set; }
        /// <summary>Texto del chip del episodio que se está viendo ("T4 · E3").</summary>
        public string? WatchText { get; private set; }
        public bool WatchVisible => _watchFraction > 0.015;
        /// <summary>El episodio donde quedó la reproducción — card marcada con borde dorado + play.</summary>
        public bool IsWatching { get; private set; }
        public void SetWatch(string? text, double fraction, bool watching = false)
        {
            _watchFraction = Math.Clamp(fraction, 0, 1);
            WatchPercent = _watchFraction * 100;
            WatchText = text;
            IsWatching = watching;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WatchPercent)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WatchText)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WatchVisible)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsWatching)));
        }

        /// <summary>Duración del episodio "00:40:00" → "40:00" (o "1:02:40" si pasa de la hora).</summary>
        public string EpisodeDuration
        {
            get
            {
                var d = ReadText(Data, "duration");
                if (string.IsNullOrWhiteSpace(d)) return "";
                if (TimeSpan.TryParse(d, CultureInfo.InvariantCulture, out var ts))
                    return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
                return d;
            }
        }
        public string? ArtworkUrl => _artworkUri?.AbsoluteUri;
        public string? PortraitUrl => _portraitUri?.AbsoluteUri;
        public string Name { get; } = ReadText(data, "name") ?? (isLive ? "Canal sin nombre" : "Contenido sin título");
        private string? _searchText;
        private string? _actorText;
        /// <summary>name+alias+actorDisplay normalizados (minúsculas, sin diacríticos) — match ordinal rápido.</summary>
        public string SearchText => _searchText ??= NormalizeSearch(
            Name + '\n' + (ReadText(Data, "alias") ?? "") + '\n' + (ReadText(Data, "actorDisplay") ?? ""));
        public string ActorText => _actorText ??= NormalizeSearch(ReadText(Data, "actorDisplay") ?? "");

        /// <summary>minúsculas invariantes + diacríticos removidos — equivalente a CompareOptions.IgnoreCase|IgnoreNonSpace.</summary>
        public static string NormalizeSearch(string value)
        {
            var lower = value.Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(lower.Length);
            foreach (var ch in lower)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                    sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString();
        }
        public string Icon => IsLive ? "\uE7F4" : "\uE8B2";
        public string ScoreBadge { get; } =
            double.TryParse(data["score"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                            out var sc) && sc > 0
                ? sc.ToString("0.0", CultureInfo.InvariantCulture) : "";
        public bool HasSubtitles { get; } = data.Any(pair =>
            pair.Key.Contains("subtitle", StringComparison.OrdinalIgnoreCase)
            && pair.Value is JsonArray { Count: > 0 });

        /// <summary>Arte apaisado para las cards del catálogo.</summary>
        public ImageSource? Artwork
        {
            get
            {
                if (_artwork == null && _artworkUri != null && !_artworkLoading)
                {
                    _artworkLoading = true;
                    _ = LoadImageAsync(portrait: false);
                }
                return _artwork;
            }
        }

        /// <summary>
        /// Póster vertical (icon 262×370, 10–20 veces más liviano que el arte 1920×1080) para
        /// las grillas de pósters; si el asset no lo trae se usa el arte apaisado.
        /// </summary>
        public ImageSource? Poster
        {
            get
            {
                if (_poster == null && (_portraitUri ?? _artworkUri) != null && !_posterLoading)
                {
                    _posterLoading = true;
                    _ = LoadImageAsync(portrait: true);
                }
                return _poster;
            }
        }

        /// <summary>Imagen de la card del catálogo: póster vertical en VOD, logo apaisado en canales.</summary>
        public ImageSource? CardArt => IsLive ? Artwork : Poster;

        /// <summary>Lo que ya esté en memoria, sin disparar descargas.</summary>
        public ImageSource? LoadedArtwork => _artwork ?? _poster;

        private bool _artworkLoading;
        private bool _posterLoading;

        private async Task LoadImageAsync(bool portrait)
        {
            var uri = portrait ? _portraitUri ?? _artworkUri! : _artworkUri!;
            // sin póster vertical se comparte la miniatura apaisada (una sola descarga del original)
            var width = portrait && _portraitUri != null ? 262 : 416;
            BitmapSource? image = null;
            var dropped = false;
            try
            {
                image = await ImageCache.GetAsync(uri, width).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { dropped = true; }
            catch { }

            if (portrait)
            {
                _poster = image;
                _posterLoading = false;
            }
            else
            {
                _artwork = image;
                _artworkLoading = false;
            }
            // dropped: la cola descartó la petición por vieja — si la card sigue en pantalla
            // el binding relee la propiedad y la vuelve a pedir; un fallo real no se reintenta en bucle.
            if (image != null || dropped)
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(
                    portrait ? nameof(Poster) : nameof(Artwork)));
                if (portrait != IsLive)
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardArt)));
            }
        }

        private static Uri? GetArtworkUri(JsonObject data)
        {
            if (WebUri(ReadText(data, "posterUrl")) is { } direct) return direct;
            if (data["posterList"] is not JsonArray posters) return null;
            if (WebUri(ReadText(PickPoster(posters, portrait: false), "fileUrl")) is { } landscape) return landscape;

            for (var index = posters.Count - 1; index >= 0; index--)
                if (WebUri(ReadText(posters[index] as JsonObject, "fileUrl")) is { } poster)
                    return poster;
            return null;
        }

        /// <summary>Último póster de la orientación pedida (icon 262×370 = vertical; poster/stage = apaisado).</summary>
        public static JsonObject? PickPoster(JsonArray? posters, bool portrait)
        {
            if (posters == null) return null;
            for (var index = posters.Count - 1; index >= 0; index--)
                if (posters[index] is JsonObject poster && IsPortrait(poster) == portrait
                    && WebUri(ReadText(poster, "fileUrl")) != null)
                    return poster;
            return null;
        }

        private static bool IsPortrait(JsonObject poster)
        {
            var parts = (ReadText(poster, "size") ?? "").Split('x', '*');
            return parts.Length == 2 && int.TryParse(parts[0], out var width)
                && int.TryParse(parts[1], out var height) && height > width;
        }

        private static Uri? WebUri(string? value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }

    private sealed class ColItem(JsonObject data)
    {
        public int Id { get; } = data["id"] is JsonValue id && id.TryGetValue<int>(out var value) ? value : 0;
        public string Code { get; } = ReadText(data, "code") ?? "";
        public string Name => Code switch
        {
            "masnew_live" => "TV",
            "masnew_featured" => "DESTACADOS",
            "masnew_movies" => "PELÍCULAS",
            "masnew_series" => "SERIES",
            "masnew_kids" => "KIDS",
            "masnew_anime" => "ANIME",
            "masnew_explorar" => "EXPLORAR",
            "masnew_free" => "GRATIS",
            "masnew_adult" => "ADULTOS",
            "masnew_search" => "TOP BÚSQUEDAS",
            _ => (ReadText(data, "name") ?? "").ToUpperInvariant(),
        };
        public bool IsLive => Code.Contains("live", StringComparison.OrdinalIgnoreCase);
        public bool IsExplore => Code.Contains("explorar", StringComparison.OrdinalIgnoreCase);
        public string Icon => IsLive ? "\uE7F4"
            : Code.Contains("featured", StringComparison.OrdinalIgnoreCase) ? "\uE734"
            : Code.Contains("series", StringComparison.OrdinalIgnoreCase) ? "\uE8FD"
            : Code.Contains("movie", StringComparison.OrdinalIgnoreCase) ? "\uE8B2"
            : "\uE8A9";
    }
}
