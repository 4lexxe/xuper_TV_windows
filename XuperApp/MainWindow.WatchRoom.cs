using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace XuperApp;

public partial class MainWindow
{
    private WatchRoomWindow? _roomWindow;
    private WatchRoomHost? _roomHost;
    private CancellationTokenSource? _roomGuest;
    private DispatcherTimer? _roomTimer;
    private WatchRoomState? _roomState;
    private long _roomStateReceived;
    private int _roomMediaVersion;
    private int _roomSeekVersion;
    private int? _roomAttemptedMedia;
    private int? _roomAppliedSeek;
    private long _roomNextCorrection;
    private string _roomStatus = "";

    internal bool HostsWatchRoom => _roomHost != null;
    internal bool HasWatchRoom => HostsWatchRoom || _roomGuest != null;
    private bool IsRoomGuest => _roomGuest != null;
    internal string WatchRoomStatus => _roomStatus;

    private void WatchRoom_Click(object sender, RoutedEventArgs e)
    {
        if (_roomWindow != null)
        {
            _roomWindow.Activate();
            return;
        }
        _roomWindow = new WatchRoomWindow(this) { Owner = this };
        _roomWindow.Closed += (_, _) => _roomWindow = null;
        _roomWindow.Show();
    }

    internal static string SuggestRoomAddress()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .Select(adapter => adapter.GetIPProperties())
            .OrderByDescending(properties => properties.GatewayAddresses.Any(
                gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(properties => properties.UnicastAddresses)
            .Select(info => info.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(address) && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            ?.ToString() ?? "127.0.0.1";
    }

    internal string BuildWatchRoomInvite(string address)
    {
        address = address.Trim();
        return _roomHost == null || Uri.CheckHostName(address) is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            ? "" : _roomHost.Invite(address).ToString();
    }

    internal void HostWatchRoom()
    {
        if (HasWatchRoom) return;
        try
        {
            _roomHost = new WatchRoomHost();
            StartRoomTimer();
            PublishWatchRoomState();
            _ = OpenRoomPortAsync();
        }
        catch (SocketException)
        {
            SetRoomStatus("No se pudo abrir el puerto TCP 45827. Puede haber otra sala abierta en esta PC.");
        }
        catch (CryptographicException)
        {
            SetRoomStatus("Windows no pudo preparar la conexión cifrada de la sala.");
        }
    }

    /// <summary>
    /// Redes distintas: intenta abrir el puerto en el router (UPnP IGD) y pone la
    /// IP pública en la invitación. Si el router no coopera, avisa qué hacer.
    /// </summary>
    private async Task OpenRoomPortAsync()
    {
        var publicIp = await NatTraversal.TryOpenPortAsync(WatchRoomHost.Port, _lifetime.Token);
        var mapped = publicIp != null;
        publicIp ??= await NatTraversal.PublicIpAsync(_lifetime.Token);
        if (publicIp == null || !HostsWatchRoom) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (!HostsWatchRoom) return;
            _roomWindow?.UsePublicAddress(publicIp);
            SetRoomStatus(mapped
                ? "Puerto abierto en el router — la invitación ya lleva tu IP pública."
                : "El router no abrió el puerto solo: redireccioná TCP 45827 a esta PC o usá una VPN (Tailscale). La invitación lleva tu IP pública por si ya lo hiciste.");
        });
    }

    internal async void JoinWatchRoom(string code)
    {
        if (HasWatchRoom) return;
        WatchRoomInvite invite;
        try { invite = WatchRoomInvite.Parse(code); }
        catch (FormatException exception)
        {
            SetRoomStatus(exception.Message);
            return;
        }

        using var guest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _roomGuest = guest;
        _roomWindow?.Refresh();
        SetRoomStatus("Conectando con el anfitrión…");
        StartRoomTimer();
        try
        {
            await WatchRoomWire.JoinAsync(invite, state => Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_roomGuest, guest)) return;
                if (_roomState == null)
                {
                    _playLoad?.Cancel();
                    if (_currentMedia != null) StopPlayback();
                }
                _roomState = state;
                _roomStateReceived = Environment.TickCount64;
                SyncFromWatchRoom();
            }), guest.Token);
            if (ReferenceEquals(_roomGuest, guest))
                LeaveWatchRoom("La sala se cerró.");
        }
        catch (OperationCanceledException) when (guest.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or
            OperationCanceledException or JsonException or ArgumentException)
        {
            if (ReferenceEquals(_roomGuest, guest))
            {
                var status = _roomState == null
                    ? "No se pudo conectar. Revisá la invitación y que la PC del anfitrión sea accesible."
                    : "La sala se cerró o se perdió la conexión.";
                LeaveWatchRoom(status);
                if (_roomWindow == null) ShowPlaybackNotice(status);
            }
        }
    }

    internal void LeaveWatchRoom(string status = "Saliste de la sala.", bool stopGuest = true)
    {
        var guest = _roomGuest;
        var hadGuestPlayback = _roomState != null;
        _roomGuest = null;
        _roomState = null;
        _roomAttemptedMedia = null;
        _roomAppliedSeek = null;
        _roomNextCorrection = 0;
        guest?.Cancel();
        if (_roomHost != null) _ = NatTraversal.ClosePortAsync(WatchRoomHost.Port, default);
        _roomHost?.Dispose();
        _roomHost = null;
        _roomTimer?.Stop();
        if (guest != null && stopGuest && hadGuestPlayback)
        {
            _playLoad?.Cancel();
            if (_currentMedia != null) StopPlayback();
        }
        else if (guest != null && stopGuest && _currentMedia != null) UpdatePauseButton();
        _roomWindow?.Refresh();
        SetRoomStatus(status);
    }

    private void StartRoomTimer()
    {
        if (_roomTimer == null)
        {
            _roomTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
            _roomTimer.Tick += (_, _) =>
            {
                if (HostsWatchRoom) PublishWatchRoomState();
                else SyncFromWatchRoom();
            };
        }
        _roomTimer.Start();
    }

    private void SetRoomStatus(string status)
    {
        if (_roomStatus == status) return;
        _roomStatus = status;
        _roomWindow?.Refresh();
    }

    private void PublishWatchRoomState()
    {
        if (_roomHost is not { } host) return;
        WatchRoomTitle? title = null;
        long position = 0;
        long duration = 0;
        var playing = false;
        if (_currentMedia != null && _playingItem is { IsLive: false, ContentId: { Length: > 0 } id } item)
        {
            var adult = item.IsAdult || IsKnownAdult(id) ||
                (item.SeriesContentId is { } series && IsKnownAdult(series)) || _detailItem?.IsAdult == true;
            title = new WatchRoomTitle(id, item.SeriesContentId, item.Name[..Math.Min(item.Name.Length, 180)], adult);
            position = Math.Clamp(_seekTargetTime ?? Math.Max(_pendingResumeMs, _player.Time), 0, 172_800_000);
            duration = Math.Clamp(PlaybackDurationMs(_player.Length), 0, 172_800_000);
            playing = _player.State != VLCState.Paused;
        }
        host.Publish(new WatchRoomState(title, position, duration, playing, _roomMediaVersion, _roomSeekVersion));
        var count = host.GuestCount;
        string status = count == 1 ? "1 invitado conectado." : $"{count} invitados conectados.";
        SetRoomStatus(title == null ? $"{status} Elegí una película o un episodio del catálogo."
            : $"{status} {title.Name}");
    }

    private void SyncFromWatchRoom()
    {
        if (_roomGuest is not { } guest || _roomState is not { } state) return;
        if (state.Title is not { } title)
        {
            if (_roomAttemptedMedia.HasValue)
            {
                _playLoad?.Cancel();
                if (_currentMedia != null) StopPlayback();
                _roomAttemptedMedia = null;
            }
            SetRoomStatus("En la sala. Esperando que el anfitrión elija algo.");
            return;
        }

        if (!_adultUnlocked && (title.Adult || IsKnownAdult(title.ContentId) ||
            title.SeriesId is { } series && IsKnownAdult(series)))
        {
            _playLoad?.Cancel();
            if (_currentMedia != null) StopPlayback();
            _roomAttemptedMedia = null;
            SetRoomStatus("Este título está bloqueado por el control parental.");
            return;
        }
        if (_catalog == null)
        {
            SetRoomStatus("Conectá tu catálogo de Xuper para reproducir lo que elija el anfitrión.");
            return;
        }

        if (_roomAttemptedMedia != state.MediaVersion)
        {
            _roomAttemptedMedia = state.MediaVersion;
            _roomAppliedSeek = null;
            _roomNextCorrection = 0;
            _ = OpenWatchRoomTitleAsync(title, state.MediaVersion, guest.Token);
            return;
        }
        if (_currentMedia == null || _playingItem?.ContentId != title.ContentId ||
            _waitingForPlayback || _seekStartedAt.HasValue) return;

        var now = Environment.TickCount64;
        var target = state.PositionMs + (state.Playing ? Math.Clamp(now - _roomStateReceived, 0, 2000) : 0);
        var length = PlaybackDurationMs(_player.Length);
        if (length <= 0) length = state.DurationMs;
        var newSeek = _roomAppliedSeek != state.SeekVersion;
        var difference = Math.Abs(target - Math.Max(0, _player.Time));
        if (length > 0 && (newSeek || now >= _roomNextCorrection) &&
            difference > (newSeek || !state.Playing ? 650 : 1800))
        {
            target = Math.Clamp(target, 0, Math.Max(0, length - 250));
            _roomAppliedSeek = state.SeekVersion;
            _roomNextCorrection = now + 3500;
            BeginSeek((float)(target / (double)length), target);
            return;
        }
        _roomAppliedSeek = state.SeekVersion;
        if (_player.CanPause && (_player.State == VLCState.Paused) == state.Playing)
            _player.SetPause(!state.Playing);
    }

    private async Task OpenWatchRoomTitleAsync(WatchRoomTitle title, int version, CancellationToken token)
    {
        SetRoomStatus($"Cargando {title.Name}…");
        var item = new CatalogItem(new JsonObject
        {
            ["contentId"] = title.ContentId,
            ["seriesContentId"] = title.SeriesId,
            ["name"] = title.Name,
        }, isLive: false);
        await PlayItemAsync(item, WatchRoomButton, fromRoom: true, roomToken: token);
        if (!token.IsCancellationRequested && _roomAttemptedMedia == version)
            SetRoomStatus(_playingItem == item ? $"En la sala con el anfitrión. {title.Name}"
                : "No se pudo reproducir este título con tu catálogo.");
    }
}
