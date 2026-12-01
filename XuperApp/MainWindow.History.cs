using System.Text.Json.Nodes;
using System.Windows;

namespace XuperApp;

/// <summary>
/// Historial: "Seguir viendo" (con progreso pendiente) + "Vistos" (terminados),
/// alimentado por WatchProgress. Los episodios abren la ficha de su serie —
/// ahí el pill "Continuar" retoma el capítulo exacto.
/// </summary>
public partial class MainWindow
{
    private bool _showingHistory;

    private void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingColumns) return;
        _sectionLoad?.Cancel();
        _showingHistory = true;
        _showingFavorites = false;
        ColumnsList.SelectedItem = null;
        ResetSectionView("Historial", "");
        DisplayHistory();
    }

    private void DisplayHistory()
    {
        var items = WatchProgress.History();
        var pending = items.Where(i => !i.Done).Select(HistoryCard).ToList();
        var done = items.Where(i => i.Done).Take(40).Select(HistoryCard).ToList();
        var rows = new List<CatalogRow>();
        if (pending.Count > 0) rows.Add(new CatalogRow("Seguir viendo", pending));
        if (done.Count > 0) rows.Add(new CatalogRow("Vistos recientemente", done));
        _rows = rows;
        SearchFrame.IsEnabled = items.Count > 0;
        if (items.Count == 0)
            ShowCatalogState("Todavía no viste nada", "Las películas y episodios que reproduzcas aparecen acá.");
        else
            RenderCatalogRows();
    }

    private static CatalogItem HistoryCard(WatchProgress.HistoryItem h)
    {
        var isSeries = h.SeriesId != null;
        var name = h.Name ?? "Sin título";
        var where = JoinPresent(" ", h.Season, h.Ep is { Length: > 0 } ep ? $"E{ep}" : null);
        return new CatalogItem(new JsonObject
        {
            ["contentId"] = isSeries ? h.SeriesId : h.Id,
            ["type"] = isSeries ? "0" : "1",
            ["name"] = where.Length > 0 ? $"{name} · {where}" : name,
            ["posterUrl"] = h.Art,
            ["posterList"] = h.Poster is { } poster
                ? new JsonArray(new JsonObject { ["fileUrl"] = poster, ["size"] = "262x370" })
                : null,
        }, isLive: false);
    }
}
