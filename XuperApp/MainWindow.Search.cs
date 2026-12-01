using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace XuperApp;

public partial class MainWindow
{
    private const int SearchPageSize = 200;
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce =
        new() { Interval = TimeSpan.FromMilliseconds(170) };
    private List<CatalogItem> _searchMatches = [];
    private System.Collections.ObjectModel.ObservableCollection<CatalogItem> _searchShown = new();
    private Task _searchRun = Task.CompletedTask;
    private int _searchVersion;
    private int _searchFill;
    private const string LetterKeys = "A B C D E F G H I J K L M N Ñ O P Q R S T U V W X Y Z Á É Í Ó Ú Ü";
    private const string NumberKeys = "1 2 3 4 5 6 7 8 9 0 - . , : ? ! ¿ ¡ & ( )";
    private int _searchLimit = SearchPageSize;
    private bool _numericSearchKeys;
    private bool _returnToSearch;

    private void FocusSearch_Click(object sender, RoutedEventArgs e) => OpenCatalogSearch();
    private void CloseSearch_Click(object sender, RoutedEventArgs e) => CloseCatalogSearch();

    private void OpenCatalogSearch()
    {
        if (!SearchFrame.IsEnabled) return;
        if (SearchView.Visibility != Visibility.Visible)
        {
            SearchKeys.ItemsSource ??= LetterKeys.Split(' ');
            CatalogView.Visibility = Visibility.Collapsed;
            SearchView.Visibility = Visibility.Visible;
            SearchStatus.Text = "";
            UpdateSearchHint();
            RenderSearchResults();
        }
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void CloseCatalogSearch()
    {
        SearchView.Visibility = Visibility.Collapsed;
        _searchDebounce.Stop();
        _searchVersion++;
        _searchFill++;
        SearchBox.Clear();
        SearchAll.IsChecked = true;
        SearchResultsList.ItemsSource = null;
        CatalogView.Visibility = Visibility.Visible;
        CatalogSearchButton.Focus();
    }

    private void UpdateSearchHint()
    {
        var label = _searchIndex is { Count: > 0 and var count }
            ? $"Título, alias o elenco · {count:N0} títulos" : "Buscar en todo el catálogo";
        SearchPlaceholder.Text = label;
        AutomationProperties.SetName(SearchBox, label);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var empty = SearchBox.Text.Length == 0;
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (SearchView.Visibility != Visibility.Visible) return;
        SearchStatus.Text = "";
        // No se busca en cada tecla: se espera una pausa breve para que escribir sea fluido.
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void SearchDebounce_Tick(object? sender, EventArgs e)
    {
        _searchDebounce.Stop();
        RenderSearchResults();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SearchScope_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchView?.Visibility == Visibility.Visible && SearchResultsList != null) RenderSearchResults();
    }

    private void RenderSearchResults() => _searchRun = RunSearchAsync();

    /// <summary>
    /// Búsqueda GLOBAL (todas las categorías, también parado en Favoritos). El recorrido de
    /// los ~100K títulos corre fuera del hilo de la interfaz; si llega otra consulta antes de
    /// terminar, este resultado se descarta.
    /// </summary>
    private async Task RunSearchAsync()
    {
        _searchDebounce.Stop();
        var version = ++_searchVersion;
        var query = SearchBox.Text.Trim();
        var castOnly = SearchCast.IsChecked == true;
        var index = _searchIndex ?? [];
        var rows = _rows;
        var unlocked = _adultUnlocked;
        List<CatalogItem> matches;
        try
        {
            matches = await Task.Run(() => FindSearchMatches(query, castOnly, index, rows, unlocked));
        }
        catch
        {
            return;
        }
        if (version != _searchVersion || SearchView.Visibility != Visibility.Visible) return;

        var suggestions = query.Length == 0;
        _searchMatches = matches;
        _searchLimit = Math.Min(SearchPageSize, matches.Count);
        _searchShown = new System.Collections.ObjectModel.ObservableCollection<CatalogItem>();
        SearchResultsList.ItemsSource = _searchShown;
        ImageCache.Prioritize();
        FillSearchResults(0);
        SearchResultTitle.Text = suggestions ? "Sugerencias del catálogo" : "Resultados de búsqueda";
        SearchResultCount.Text = CountLabel(matches.Count, suggestions ? "título" : "resultado",
            suggestions ? "títulos" : "resultados");
        SearchEmpty.Text = suggestions ? "Todavía no hay títulos para mostrar." : "No encontramos coincidencias. Probá con otro término.";
        SearchEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<CatalogItem> FindSearchMatches(string query, bool castOnly, List<CatalogItem> index,
        IReadOnlyList<CatalogRow> rows, bool unlocked)
    {
        var suggestions = query.Length == 0;
        var q = CatalogItem.NormalizeSearch(query);
        var limit = suggestions ? 12 : int.MaxValue;
        var results = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        bool Hit(CatalogItem item) => suggestions
            ? !castOnly || !string.IsNullOrWhiteSpace(item.ActorText)
            : (castOnly ? item.ActorText : item.SearchText).Contains(q, StringComparison.Ordinal);

        void Take(CatalogItem item)
        {
            if (results.Count < limit && Hit(item) && seen.Add(SearchItemKey(item))) results.Add(item);
        }

        // El índice ya trae marcado el contenido +18; la clave de duplicados solo se arma para los aciertos.
        foreach (var item in index)
        {
            if (results.Count >= limit) break;
            if (unlocked || !item.IsAdult) Take(item);
        }
        foreach (var item in rows.SelectMany(row => row.Items))
        {
            if (results.Count >= limit) break;
            if (!unlocked && (item.IsAdult || IsKnownAdult(item.ContentId))) continue;
            Take(item);
        }
        if (!suggestions && !castOnly && index.Count == 0)
            foreach (var item in rows.Where(row => Matches(row.Title, query)).SelectMany(row => row.Items))
                if (seen.Add(SearchItemKey(item))) results.Add(item);
        if (suggestions || castOnly) return results;

        // Primero los títulos que empiezan con lo escrito, después los que lo contienen en el nombre.
        int Rank(CatalogItem item)
        {
            var at = item.SearchText.IndexOf(q, StringComparison.Ordinal);
            var nameEnd = item.SearchText.IndexOf('\n');
            return at == 0 ? 0 : at > 0 && at < nameEnd ? 1 : 2;
        }
        return results.OrderBy(Rank).ToList();
    }

    private bool IsKnownAdult(string? contentId)
    {
        if (contentId == null) return false;
        lock (_adultIds) return _adultIds.Contains(contentId);
    }

    /// <summary>
    /// Agrega las tarjetas por tandas con prioridad menor que el teclado: crear 200 de una
    /// sola vez congela la ventana; así la primera pantalla aparece ya y el resto se completa solo.
    /// </summary>
    private void FillSearchResults(int from)
    {
        var fill = ++_searchFill;
        var shown = _searchShown;
        var matches = _searchMatches;
        var target = _searchLimit;

        void AddChunk(int start, int size)
        {
            if (fill != _searchFill || !ReferenceEquals(shown, _searchShown)) return;
            var end = Math.Min(start + size, target);
            for (var index = start; index < end; index++) shown.Add(matches[index]);
            if (end < target)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    () => AddChunk(end, 16));
        }

        AddChunk(from, from == 0 ? 32 : 16);
    }

    /// <summary>Scroll infinito: al llegar cerca del fondo carga la siguiente tanda de 200.</summary>
    private void SearchResults_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_searchShown.Count < _searchLimit || _searchLimit >= _searchMatches.Count) return;
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 420) return;
        var from = _searchLimit;
        _searchLimit = Math.Min(_searchLimit + SearchPageSize, _searchMatches.Count);
        FillSearchResults(from);
    }

    private static string SearchItemKey(CatalogItem item) =>
        item.IsLive ? $"canal:{ReadText(item.Data, "channelCode") ?? item.Name}"
                    : $"vod:{item.ContentId ?? item.Name}";

    private void SearchSubmit_Click(object sender, RoutedEventArgs e) => _ = FocusFirstSearchResultAsync();

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = FocusFirstSearchResultAsync();
    }

    private async Task FocusFirstSearchResultAsync()
    {
        if (_searchDebounce.IsEnabled) RenderSearchResults(); // Enter no espera la pausa de tipeo
        await _searchRun;
        if (SearchResultsList.Items.Count == 0) return;
        SearchResultsList.SelectedIndex = 0;
        SearchResultsList.ScrollIntoView(SearchResultsList.SelectedItem);
        SearchResultsList.UpdateLayout();
        if (SearchResultsList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem result) result.Focus();
    }

    private void SearchKeyboardMode_Click(object sender, RoutedEventArgs e)
    {
        _numericSearchKeys = !_numericSearchKeys;
        SearchKeys.ItemsSource = (_numericSearchKeys ? NumberKeys : LetterKeys).Split(' ');
        SearchKeyboardMode.Content = _numericSearchKeys ? "ABC" : "123";
        SearchKeyboardMode.ToolTip = _numericSearchKeys ? "Letras" : "Números y símbolos";
    }

    private void SearchKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string key }) InsertSearchText(key);
    }

    private void SearchSpace_Click(object sender, RoutedEventArgs e) => InsertSearchText(" ");

    private void InsertSearchText(string value)
    {
        var start = SearchBox.SelectionStart;
        SearchBox.SelectedText = value;
        SearchBox.Select(start + value.Length, 0);
    }

    private void SearchBackspace_Click(object sender, RoutedEventArgs e)
    {
        var start = SearchBox.SelectionStart;
        if (SearchBox.SelectionLength == 0)
        {
            if (start == 0) return;
            var count = start >= 2 && char.IsSurrogatePair(SearchBox.Text, start - 2) ? 2 : 1;
            SearchBox.Select(start - count, count);
        }
        InsertSearchText("");
    }
}
