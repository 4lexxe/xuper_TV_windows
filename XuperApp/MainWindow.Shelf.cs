using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using XuperCore;

namespace XuperApp;

/// <summary>
/// "Ver todo" de una colección — equivalente a la pantalla shelf del APK:
/// v3/getShelveData con columnType=2 y numDisplay=0 → la colección completa
/// paginada de a 60. Grilla vertical con tarjetas + "Cargar más".
/// </summary>
public partial class MainWindow
{
    private CatalogRow? _shelfRow;
    private int _shelfPage;
    private int _shelfTotal;
    private bool _shelfActive;
    private readonly List<CatalogItem> _shelfItems = [];
    private CancellationTokenSource? _shelfLoad;

    private async void Shelf_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: CatalogRow row } || row.ShelveId == 0 || _catalog == null)
            return;

        _shelfLoad?.Cancel();
        ImageCache.Prioritize();
        _shelfRow = row;
        _shelfPage = 0;
        _shelfTotal = 0;
        _shelfItems.Clear();
        _shelfActive = true;
        ShelfTitle.Text = row.Title;
        ShelfCount.Text = "";
        ShelfList.ItemsSource = null;
        ShelfMore.Visibility = Visibility.Collapsed;
        ShelfView.Visibility = Visibility.Visible;
        await LoadShelfPageAsync();
    }

    private async Task LoadShelfPageAsync()
    {
        if (_shelfRow == null || _catalog == null) return;
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _shelfLoad = load;
        ShelfProgress.Visibility = Visibility.Visible;
        ShelfMore.Visibility = Visibility.Collapsed;
        try
        {
            var response = await ActiveCatalog.GetShelveDataAsync(
                _shelfRow.ShelveId, "2", pageNum: _shelfPage + 1, pageSize: 60,
                numDisplay: 0, ct: load.Token);
            var data = Data(response);
            _shelfPage++;
            _shelfTotal = data?["assetListTotalSize"] is JsonValue t && t.TryGetValue<int>(out var tot)
                ? tot : _shelfItems.Count;
            var added = (data?["assetList"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(asset => new CatalogItem(asset, isLive: false))
                .Where(item => item.ContentId is { Length: > 0 }).ToList();
            _shelfItems.AddRange(added);
            ShelfList.ItemsSource = null;
            ShelfList.ItemsSource = _shelfItems;
            ShelfCount.Text = $"{_shelfItems.Count:N0} de {_shelfTotal:N0}";
            ShelfMore.Visibility = _shelfItems.Count < _shelfTotal && added.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            if (_shelfPage == 1 && ShelfList.Items.Count > 0)
            {
                ShelfList.SelectedIndex = 0;
                (ShelfList.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (ResultException ex) when (IsSessionError(ex) && !load.IsCancellationRequested)
        {
            if (await TryAutoSessionAsync(load.Token) && !load.IsCancellationRequested)
                await LoadShelfPageAsync();
            else
                ShelfCount.Text = SessionConflictHelp;
        }
        catch (Exception)
        {
            if (!load.IsCancellationRequested)
                ShelfCount.Text = "No se pudo cargar la colección";
        }
        finally
        {
            ShelfProgress.Visibility = Visibility.Collapsed;
            if (_shelfLoad == load) _shelfLoad = null;
        }
    }

    private async void ShelfMore_Click(object sender, RoutedEventArgs e) => await LoadShelfPageAsync();

    private void ShelfBack_Click(object sender, RoutedEventArgs e) => CloseShelf();

    private void CloseShelf()
    {
        _shelfLoad?.Cancel();
        _shelfActive = false;
        ShelfView.Visibility = Visibility.Collapsed;
        ShelfList.ItemsSource = null;
        _shelfItems.Clear();
        _shelfRow = null;
    }
}
