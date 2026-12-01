using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace XuperApp;

public partial class MainWindow
{
    private readonly string _libraryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC", "library.json");

    private List<LocalMedia> _library = [];
    private bool _libraryLoaded;
    private bool _libraryReadFailed;
    private bool _catalogOpened;
    private bool _importingPlaylist;

    private void LoadLocalLibrary()
    {
        if (_libraryLoaded) return;
        _libraryLoaded = true;
        try
        {
            if (File.Exists(_libraryPath))
            {
                var stored = JsonSerializer.Deserialize<List<LocalMedia>>(File.ReadAllText(_libraryPath)) ?? [];
                _library = stored.Where(item => item is { Source: not null, Title.Length: > 0 } && LocalMedia.Supports(item.Source))
                    .DistinctBy(item => item.Key).ToList();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _libraryReadFailed = true;
            LibraryFeedback.Text = "No se pudo abrir la biblioteca guardada.";
        }
        UpdateLibraryView();
    }

    private async void OpenProviderCatalog_Click(object sender, RoutedEventArgs e)
    {
        LibraryView.Visibility = Visibility.Collapsed;
        CatalogView.Visibility = Visibility.Visible;
        if (_catalogOpened) return;

        _catalogOpened = true;
        await LoadColumnsAsync();
    }

    private void ReturnToLibrary_Click(object sender, RoutedEventArgs e)
    {
        CatalogView.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Visible;
        AddVideosButton.Focus();
    }

    private void AddVideos_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Agregar videos a mi biblioteca",
            Filter = "Archivos multimedia|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v;*.ts;*.m2ts;*.wmv;*.mpeg;*.mpg;*.flv;*.mp3;*.wav;*.flac;*.ogg|Todos los archivos|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true) AddLibraryEntries(dialog.FileNames.Select(LocalMedia.FromFile));
    }

    private void PlaylistOptions_Click(object sender, RoutedEventArgs e)
    {
        var menu = ImportPlaylistButton.ContextMenu;
        menu.PlacementTarget = ImportPlaylistButton;
        menu.IsOpen = true;
    }

    private async void ImportPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar listas M3U",
            Filter = "Listas M3U|*.m3u;*.m3u8",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            await ImportPlaylistsAsync(dialog.FileNames.Select(path => new Uri(path)));
    }

    private void ShowPlaylistLink_Click(object sender, RoutedEventArgs e)
    {
        ImportPlaylistButton.ContextMenu.IsOpen = false;
        PlaylistLinkPanel.Visibility = Visibility.Visible;
        PlaylistLinkBox.Focus();
    }

    private void HidePlaylistLink_Click(object sender, RoutedEventArgs e) => HidePlaylistLink();

    private void HidePlaylistLink()
    {
        PlaylistLinkPanel.Visibility = Visibility.Collapsed;
        PlaylistLinkBox.Clear();
        ImportPlaylistButton.Focus();
    }

    private async void PlaylistLinkBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ImportPlaylistLinkAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HidePlaylistLink();
        }
    }

    private async void ImportPlaylistLink_Click(object sender, RoutedEventArgs e) => await ImportPlaylistLinkAsync();

    private async Task ImportPlaylistLinkAsync()
    {
        if (_importingPlaylist) return;
        if (!Uri.TryCreate(PlaylistLinkBox.Text.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            LibraryFeedback.Text = "Ingresá un enlace que empiece con https:// o http://.";
            PlaylistLinkBox.Focus();
            return;
        }
        if (await ImportPlaylistsAsync([uri])) HidePlaylistLink();
    }

    private async Task<bool> ImportPlaylistsAsync(IEnumerable<Uri> sources)
    {
        if (_importingPlaylist) return false;
        _importingPlaylist = true;
        ImportPlaylistButton.IsEnabled = false;
        PlaylistLinkPanel.IsEnabled = false;
        LibraryFeedback.Text = "Importando listas…";
        var imported = new List<LocalMedia>();
        var unreadable = 0;
        var token = _lifetime.Token;
        try
        {
            foreach (var source in sources)
            {
                try
                {
                    var items = source.IsFile ? await LocalMedia.ReadPlaylistAsync(source.LocalPath, token)
                        : await LocalMedia.ReadWebPlaylistAsync(source, token);
                    imported.AddRange(items);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException ||
                                            ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    unreadable++;
                }
            }
            if (token.IsCancellationRequested) return false;
            var message = unreadable switch
            {
                0 when imported.Count == 0 => "Las listas no contienen videos o enlaces compatibles.",
                0 => "",
                1 => "No se pudo leer una de las listas.",
                _ => $"No se pudieron leer {CountLabel(unreadable, "lista", "listas")}.",
            };
            AddLibraryEntries(imported, message);
            return imported.Count > 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        finally
        {
            _importingPlaylist = false;
            ImportPlaylistButton.IsEnabled = true;
            PlaylistLinkPanel.IsEnabled = true;
        }
    }

    private void AddLibraryEntries(IEnumerable<LocalMedia> entries, string message = "")
    {
        var updated = new List<LocalMedia>(_library);
        var known = _library.Select(item => item.Key).ToHashSet();
        updated.AddRange(entries.Where(item => known.Add(item.Key)));
        var added = updated.Count - _library.Count;
        if (added == 0)
        {
            LibraryFeedback.Text = message.Length == 0 ? "No se encontraron títulos nuevos." : message;
            return;
        }

        var selected = updated[_library.Count];
        LibrarySearch.Clear();
        CommitLibrary(updated, selected, $"{CountLabel(added, "título agregado", "títulos agregados")}. {message}".TrimEnd());
    }

    private void CommitLibrary(List<LocalMedia> updated, LocalMedia? selected, string feedback)
    {
        var saved = false;
        if (!_libraryReadFailed)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_libraryPath)!);
                WriteTextAtomically(_libraryPath, JsonSerializer.Serialize(updated));
                saved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        _library = updated;
        LibraryFeedback.Text = saved ? feedback : "Cambios disponibles durante esta ejecución. No se pudo guardar la biblioteca.";
        UpdateLibraryView(selected);
    }

    private void UpdateLibraryView(LocalMedia? selected = null)
    {
        selected ??= LibraryItems.SelectedItem as LocalMedia;
        var query = LibrarySearch.Text.Trim();
        var visible = query.Length == 0 ? _library : _library
            .Where(item => Matches(item.Title, query) || Matches(item.Location, query)).ToList();
        LibraryItems.ItemsSource = visible;
        LibraryItems.SelectedItem = selected;
        if (selected != null && LibraryItems.SelectedItem != null) LibraryItems.ScrollIntoView(selected);
        LibraryCount.Text = CountLabel(visible.Count, query.Length == 0 ? "título" : "resultado",
            query.Length == 0 ? "títulos" : "resultados");
        LibraryEmptyText.Text = query.Length == 0
            ? "Agregá un video o importá una lista M3U para empezar."
            : "No encontramos coincidencias.";
        LibraryEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LibrarySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_libraryLoaded) UpdateLibraryView();
    }

    private void ClearLibrarySearch_Click(object sender, RoutedEventArgs e)
    {
        LibrarySearch.Clear();
        LibrarySearch.Focus();
    }

    private void LibraryItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = LibraryItems.SelectedItem != null;
        PlayLibraryItemButton.IsEnabled = selected;
        RemoveLibraryItemButton.IsEnabled = selected;
    }

    private async void LibraryItems_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(LibraryItems, source) is ListBoxItem { Content: LocalMedia media } item)
        {
            e.Handled = true;
            await PlayFromLibraryAsync(media, item);
        }
    }

    private async void LibraryItems_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.IsRepeat && LibraryItems.SelectedItem is LocalMedia media)
        {
            e.Handled = true;
            await PlayFromLibraryAsync(media, Keyboard.FocusedElement ?? LibraryItems);
        }
        else if (e.Key == Key.Delete && !e.IsRepeat)
        {
            RemoveLibrarySelection();
            e.Handled = true;
        }
    }

    private async void PlayLibraryItem_Click(object sender, RoutedEventArgs e)
    {
        if (LibraryItems.SelectedItem is LocalMedia media)
            await PlayFromLibraryAsync(media, PlayLibraryItemButton);
    }

    private async Task PlayFromLibraryAsync(LocalMedia media, IInputElement source)
    {
        if (IsFullPlayerVisible || IsRoomGuest) return;
        if (media.Source.IsFile && !File.Exists(media.Source.LocalPath))
        {
            LibraryFeedback.Text = "No se encontró el archivo. Si lo moviste, agregalo desde su nueva ubicación.";
            return;
        }

        LibraryFeedback.Text = "";
        _playLoad?.Cancel();
        if (_currentMedia != null) StopPlayback();
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _playLoad = load;
        _playbackSource = source;
        try { await StartPlaybackAsync(media.Source.AbsoluteUri, media.Title, load.Token); }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!load.IsCancellationRequested) LibraryFeedback.Text = "No se pudo abrir el video.";
        }
        finally
        {
            if (ReferenceEquals(_playLoad, load)) _playLoad = null;
        }
    }

    private void RemoveLibraryItem_Click(object sender, RoutedEventArgs e) => RemoveLibrarySelection();

    private void RemoveLibrarySelection()
    {
        if (LibraryItems.SelectedItem is not LocalMedia selected) return;
        var remaining = _library.Where(item => item.Key != selected.Key).ToList();
        CommitLibrary(remaining, null, "Título quitado de la biblioteca.");
    }
}
