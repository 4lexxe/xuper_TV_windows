using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;

namespace XuperApp;

internal sealed record WatchRoomTitle(string ContentId, string? SeriesId, string Name, bool Adult);

internal sealed record WatchRoomState(WatchRoomTitle? Title, long PositionMs, long DurationMs,
    bool Playing, int MediaVersion, int SeekVersion);

internal sealed record WatchRoomInvite(string Host, int Port, string Secret, string Fingerprint)
{
    public override string ToString() =>
        new UriBuilder("xuper", Host, Port, Secret) { Fragment = Fingerprint }.Uri.AbsoluteUri;

    public static WatchRoomInvite Parse(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "xuper" ||
            uri.Host.Length == 0 || uri.Port is < 1 or > 65535 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.AbsolutePath.Length != 49 || uri.Fragment.Length != 65 ||
            !uri.AbsolutePath.AsSpan(1).ToString().All(Uri.IsHexDigit) ||
            !uri.Fragment.AsSpan(1).ToString().All(Uri.IsHexDigit))
            throw new FormatException("La invitación no es válida. Copiala completa.");
        return new WatchRoomInvite(uri.IdnHost, uri.Port, uri.AbsolutePath[1..], uri.Fragment[1..]);
    }
}

internal sealed class WatchRoomHost : IDisposable
{
    public const int Port = 45827;
    private const int MaxGuests = 12;
    private readonly TcpListener _listener = new(IPAddress.Any, Port);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate;
    private readonly Task _acceptTask;
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly object _gate = new();
    private readonly List<Channel<WatchRoomState>> _guests = [];
    private WatchRoomState _state = new(null, 0, 0, false, 0, 0);
    private int _disposed;

    public WatchRoomHost()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Xuper Watch Room", key, HashAlgorithmName.SHA256);
        using var generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        // Schannel necesita una clave que pueda abrir durante el handshake.
        // La importación crea un contenedor temporal sin agregarlo al almacén de confianza.
        var pfx = generated.Export(X509ContentType.Pfx);
        try { _certificate = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        try { _listener.Start(MaxGuests); }
        catch
        {
            _certificate.Dispose();
            _stop.Dispose();
            throw;
        }
        _acceptTask = AcceptAsync();
    }

    public int GuestCount { get { lock (_gate) return _guests.Count; } }

    public WatchRoomInvite Invite(string host) =>
        new(host, Port, _secret, _certificate.GetCertHashString(HashAlgorithmName.SHA256));

    public void Publish(WatchRoomState state)
    {
        lock (_gate)
        {
            _state = state;
            foreach (var guest in _guests) guest.Writer.TryWrite(state);
        }
    }

    private async Task AcceptAsync()
    {
        var token = _stop.Token;
        var connections = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                connections.RemoveAll(connection => connection.IsCompleted);
                if (connections.Count < MaxGuests) connections.Add(ServeAsync(client, token));
                else client.Dispose();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            Channel<WatchRoomState>? updates = null;
            try
            {
                client.NoDelay = true;
                using var tls = new SslStream(client.GetStream());
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
                handshake.CancelAfter(TimeSpan.FromSeconds(8));
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificate = _certificate }, handshake.Token)
                    .ConfigureAwait(false);
                var supplied = await WatchRoomWire.ReadAsync<string>(tls, handshake.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(_secret), System.Text.Encoding.ASCII.GetBytes(supplied)))
                    return;

                updates = Channel.CreateBounded<WatchRoomState>(new BoundedChannelOptions(1)
                {
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.DropOldest,
                });
                lock (_gate)
                {
                    _guests.Add(updates);
                    updates.Writer.TryWrite(_state);
                }
                await foreach (var state in updates.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
                    write.CancelAfter(TimeSpan.FromSeconds(5));
                    await WatchRoomWire.WriteAsync(tls, state, write.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or
                System.Security.Authentication.AuthenticationException or OperationCanceledException or JsonException or ObjectDisposedException)
            { }
            finally
            {
                if (updates != null)
                    lock (_gate) _guests.Remove(updates);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _listener.Stop();
        _ = _acceptTask.ContinueWith(completed =>
        {
            _ = completed.Exception;
            _certificate.Dispose();
            _stop.Dispose();
        }, TaskScheduler.Default);
    }
}

internal static class WatchRoomWire
{
    private const int MaxMessageBytes = 4096;

    public static async Task JoinAsync(WatchRoomInvite invite, Action<WatchRoomState> receive, CancellationToken token)
    {
        using var client = new TcpClient { NoDelay = true };
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(invite.Host, invite.Port, handshake.Token).ConfigureAwait(false);
        using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            certificate != null && certificate.GetCertHashString(HashAlgorithmName.SHA256)
                .Equals(invite.Fingerprint, StringComparison.OrdinalIgnoreCase));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = invite.Host }, handshake.Token)
            .ConfigureAwait(false);
        await WriteAsync(tls, invite.Secret.ToUpperInvariant(), handshake.Token).ConfigureAwait(false);
        while (!token.IsCancellationRequested)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            read.CancelAfter(TimeSpan.FromSeconds(12));
            var state = await ReadAsync<WatchRoomState>(tls, read.Token).ConfigureAwait(false);
            if (state.PositionMs is < 0 or > 172_800_000 || state.DurationMs is < 0 or > 172_800_000 ||
                state.Title is { } title && (string.IsNullOrWhiteSpace(title.ContentId) ||
                title.ContentId.Length > 128 || title.SeriesId?.Length > 128 ||
                title.Name == null || title.Name.Length > 200))
                throw new InvalidDataException("Estado de reproducción inválido.");
            receive(state);
        }
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is < 1 or > MaxMessageBytes) throw new InvalidDataException("Mensaje de sala inválido.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Mensaje de sala vacío.");
    }

    public static async Task WriteAsync<T>(Stream stream, T message, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length > MaxMessageBytes) throw new InvalidDataException("Mensaje de sala demasiado largo.");
        var packet = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, data.Length);
        data.CopyTo(packet, 4);
        await stream.WriteAsync(packet, token).ConfigureAwait(false);
    }
}
