using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using LibVLCSharp.Shared;

namespace XuperApp;

public partial class MainWindow
{
    private static readonly (string Label, string Crop)[] PictureFormats =
    [
        ("Original", ""),
        ("Cuadrado (1:1)", "1:1"),
        ("Panorámico (16:9)", "16:9"),
        ("Cine (2,39:1)", "239:100"),
    ];

    private bool _fullscreen;
    private WindowState _previousPlayerState;
    private bool _muted;
    private bool _updatingSeek;
    private ContextMenu? _playerMenu;
    private bool _livePlayback;
    private bool _waitingForPlayback;
    private bool _buffering;
    private long? _seekStartedAt;
    private long? _seekTargetTime;
    private int _presentedFrames;
    private int _framesAtSeek;
    private long _durationSampleTime;
    private float _durationSamplePosition;
    private long _previousDurationEstimate;
    private long _estimatedDurationMs;

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_fullscreen)
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _previousPlayerState;
        }
        else
        {
            _previousPlayerState = WindowState;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        _fullscreen = !_fullscreen;
        FullscreenGlyph.Text = _fullscreen ? "\uE73F" : "\uE740";
        SetControlLabel(FullscreenButton, _fullscreen ? "Salir de pantalla completa" : "Pantalla completa", "F");
        if (IsFullPlayerVisible)
        {
            ShowPlayerHud();
            PlayerInputRoot.Focus();
        }
    }

    private static void SetControlLabel(Button button, string label, string shortcut)
    {
        button.ToolTip = $"{label} ({shortcut})";
        AutomationProperties.SetName(button, label);
    }

    private void PausePlayer_Click(object sender, RoutedEventArgs e) => TogglePause();

    private void TogglePause()
    {
        if (IsRoomGuest) return;
        if (_player.State == VLCState.Paused) _player.SetPause(false);
        else if (_player.CanPause) _player.SetPause(true);
        ShowPlayerHud();
    }

    private void SeekBack_Click(object sender, RoutedEventArgs e) => SeekBy(-10_000);

    private void SeekForward_Click(object sender, RoutedEventArgs e) => SeekBy(10_000);

    private void MutePlayer_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        _muted = !_muted;
        _player.Mute = _muted;
        UpdateMuteButton();
        ShowPlayerHud();
    }

    private void UpdateMuteButton()
    {
        MuteGlyph.Text = _muted || VolumeSlider.Value == 0 ? "\uE74F" : "\uE767";
        SetControlLabel(MuteButton, _muted ? "Activar sonido" : "Silenciar", "M");
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_player == null) return;
        _muted = false;
        ApplyVolume();
        VolumeText.Text = $"{e.NewValue:0}%";
        UpdateMuteButton();
    }

    private void ApplyVolume()
    {
        if (_player.Mute != _muted) _player.Mute = _muted;
        _player.Volume = (int)Math.Round(VolumeSlider.Value);
    }

    private void QueuePlayerUpdate(Action callback)
    {
        var media = _currentMedia;
        if (media == null) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_lifetime.IsCancellationRequested && ReferenceEquals(media, _currentMedia)) callback();
        });
    }

    private void OnPlayerBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        var buffering = e.Cache < 100f;
        QueuePlayerUpdate(() =>
        {
            if (_buffering == buffering) return;
            _buffering = buffering;
            UpdatePlayerLoading();
        });
    }

    private void ResetPlayerLoading(bool opening)
    {
        _waitingForPlayback = opening;
        _buffering = false;
        _seekStartedAt = null;
        _seekTargetTime = null;
        _presentedFrames = 0;
        UpdatePlayerLoading();
    }

    private void UpdatePlayerLoading()
    {
        var message = _seekStartedAt.HasValue
            ? (_seekTargetTime is long target ? $"Cargando desde {FormatTime(target)}…" : "Buscando posición…")
            : _waitingForPlayback ? "Cargando video…" : _buffering ? "Cargando…" : null;
        if (message == null)
        {
            var wasVisible = PlayerLoading.IsVisible;
            PlayerLoading.Visibility = Visibility.Collapsed;
            PlayerLoadingProgress.IsIndeterminate = false;
            if (wasVisible && IsFullPlayerVisible && PlayerHud.IsVisible) _hudTimer?.Start();
            return;
        }

        if (PlayerLoadingText.Text != message) PlayerLoadingText.Text = message;
        PlayerLoadingProgress.IsIndeterminate = true;
        PlayerLoading.Visibility = Visibility.Visible;
    }

    private void UpdatePlaybackActivity(MediaStats? statistics)
    {
        var displayedFrames = statistics?.DisplayedPictures ?? 0;
        var hasVideo = displayedFrames > 0;
        _presentedFrames = hasVideo ? displayedFrames : statistics?.PlayedAudioBuffers ?? 0;
        var started = _waitingForPlayback && (hasVideo ||
            statistics is { PlayedAudioBuffers: > 0 } && _player.VoutCount == 0);
        var seekFinished = false;
        if (_seekStartedAt is long seekStart && !_buffering)
        {
            var elapsed = Environment.TickCount64 - seekStart;
            // VLC todavía puede mostrar algunos cuadros del búfer anterior al salto.
            seekFinished = elapsed >= 60_000 || (elapsed >= 350 && (_player.State == VLCState.Paused ||
                _presentedFrames - _framesAtSeek >= 6));
        }
        if (!started && !seekFinished) return;
        if (started) _waitingForPlayback = false;
        if (seekFinished)
        {
            _seekStartedAt = null;
            _seekTargetTime = null;
        }
        UpdatePlayerLoading();
    }

    private long PlaybackDurationMs(long vlcLength) =>
        vlcLength > 0 ? vlcLength : _knownDurationMs > 0 ? _knownDurationMs : _estimatedDurationMs;

    private void UpdateDurationLabel(long vlcLength)
    {
        var duration = PlaybackDurationMs(vlcLength);
        var estimated = vlcLength <= 0 && _knownDurationMs <= 0 && duration > 0;
        var label = _livePlayback ? "En vivo" : duration <= 0 ? "—" :
            $"{(estimated ? "≈ " : "")}{FormatTime(duration)}";
        if (TimeTotal.Text != label) TimeTotal.Text = label;
    }

    private void ResetDurationSample()
    {
        _durationSampleTime = 0;
        _durationSamplePosition = 0;
        _previousDurationEstimate = 0;
    }

    private void ObserveDuration(long time, float position)
    {
        // En TS sin índice, la diferencia entre muestras reduce el sesgo de la lectura anticipada.
        if (time < 3_000 || position is <= 0f or >= 0.98f) return;
        if (_durationSampleTime == 0 || time < _durationSampleTime || position < _durationSamplePosition)
        {
            ResetDurationSample();
            _durationSampleTime = time;
            _durationSamplePosition = position;
            return;
        }

        var timeDelta = time - _durationSampleTime;
        var positionDelta = position - _durationSamplePosition;
        if (timeDelta < 4_000 || positionDelta < 0.001f) return;
        _durationSampleTime = time;
        _durationSamplePosition = position;

        var estimate = (long)(timeDelta / (double)positionDelta);
        if (estimate <= time || estimate > TimeSpan.FromHours(48).TotalMilliseconds) return;
        if (_previousDurationEstimate > 0 && Math.Abs(estimate - _previousDurationEstimate) <= estimate * 0.2)
            _estimatedDurationMs = (estimate + _previousDurationEstimate) / 2;
        _previousDurationEstimate = estimate;
    }

    private void Tracks_Click(object sender, RoutedEventArgs e)
    {
        var menu = PlayerMenu((Button)sender);
        AddTracks(menu, "Audio", _player.AudioTrackDescription.Select(track => (track.Id, track.Name)),
            _player.AudioTrack, id => _player.SetAudioTrack(id));
        menu.Items.Add(new Separator { Style = (Style)FindResource("ControlMenuSeparator") });
        AddTracks(menu, "Subtítulos", _player.SpuDescription.Select(track => (track.Id, track.Name)),
            _player.Spu, id => _player.SetSpu(id));
        OpenPlayerMenu(menu);
    }

    private static void AddTracks(ContextMenu menu, string label, IEnumerable<(int Id, string Name)> tracks, int active,
        Action<int> select)
    {
        menu.Items.Add(new MenuItem { Header = label, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        var count = menu.Items.Count;
        foreach (var track in tracks)
        {
            var name = track.Id < 0 ? "Desactivado" : track.Name ?? $"Pista {track.Id}";
            var option = new MenuItem { Header = name, IsCheckable = true, IsChecked = track.Id == active };
            option.Click += (_, _) => select(track.Id);
            menu.Items.Add(option);
        }
        if (menu.Items.Count == count)
            menu.Items.Add(new MenuItem { Header = "Sin pistas disponibles", IsEnabled = false });
    }

    private void Resolution_Click(object sender, RoutedEventArgs e)
    {
        uint width = 0, height = 0;
        _player.Size(0, ref width, ref height);
        var menu = PlayerMenu((Button)sender);
        menu.Items.Add(new MenuItem
        {
            Header = height > 0 && width > 0 ? $"Resolución actual · {width} × {height}" : "Resolución todavía no disponible",
            IsEnabled = false,
        });
        OpenPlayerMenu(menu);
    }

    private void PictureFormat_Click(object sender, RoutedEventArgs e)
    {
        var menu = PlayerMenu((Button)sender);
        var current = _player.CropGeometry ?? "";
        foreach (var (label, crop) in PictureFormats)
        {
            var option = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = crop == current,
                ToolTip = crop.Length == 0 ? "Mostrar el cuadro completo" : "Recortar la imagen al centro",
            };
            option.Click += (_, _) => _player.CropGeometry = crop;
            menu.Items.Add(option);
        }
        OpenPlayerMenu(menu);
    }

    private ContextMenu PlayerMenu(Button button) => new()
    {
        PlacementTarget = button,
        Placement = PlacementMode.Top,
        Style = (Style)FindResource("ControlMenu"),
    };

    private void OpenPlayerMenu(ContextMenu menu)
    {
        if (_playerMenu != null) _playerMenu.IsOpen = false;
        _playerMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (_playerMenu == menu) _playerMenu = null;
            if (IsFullPlayerVisible) ShowPlayerHud();
        };
        menu.IsOpen = true;
        if (IsFullPlayerVisible) ShowPlayerHud();
    }
}
