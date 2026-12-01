using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace XuperApp;

/// <summary>
/// Carga de pósters estilo Picasso/Glide del APK: cola con prioridad (lo último pedido
/// primero), descargas simultáneas acotadas, reintentos y caché en disco de MINIATURAS.
/// Los originales del CDN son 1920×1080 de 1.5–3.5 MB y el CDN no redimensiona; guardar
/// la miniatura ya escalada (~30 KB) hace que la segunda carga sea instantánea.
/// </summary>
internal static class ImageCache
{
    private const int MaxParallel = 8;
    private const int MaxPending = 600;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = MaxParallel,
    })
    {
        // HTTP/1.1 a propósito: con HTTP/2 todas las descargas comparten una conexión TCP y
        // un corte las frena a todas; el rendimiento medido es el mismo (lo limita el enlace).
        Timeout = TimeSpan.FromSeconds(45),
    };

    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC");
    private static readonly string ThumbDir = Path.Combine(Root, "thumbs");

    private sealed class Request(Uri uri, int width, string key)
    {
        public Uri Uri { get; } = uri;
        public int Width { get; } = width;
        public string Key { get; } = key;
        public int Epoch;
        public long Seq;
        public TaskCompletionSource<BitmapSource?> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Request> Requests = new();
    private static readonly List<Request> Pending = new();
    private static readonly ConcurrentDictionary<string, WeakReference<BitmapSource>> Memory = new();
    private static readonly ConcurrentDictionary<string, Task<byte[]?>> Downloads = new();
    private static int _running;
    private static int _epoch;
    private static long _seq;

    /// <summary>La vista cambió: lo que se pida desde ahora pasa delante de lo que quedó en cola.</summary>
    public static void Prioritize()
    {
        lock (Gate) _epoch++;
    }

    /// <summary>
    /// Imagen escalada a <paramref name="width"/> px (nunca se agranda). Devuelve null si
    /// no se pudo obtener; se cancela si la petición quedó obsoleta y fue descartada de la cola.
    /// </summary>
    public static Task<BitmapSource?> GetAsync(Uri uri, int width)
    {
        var key = UrlKey(uri) + "_" + width;
        if (Memory.TryGetValue(key, out var weak) && weak.TryGetTarget(out var cached))
            return Task.FromResult<BitmapSource?>(cached);

        var local = File.Exists(ThumbPath(key));
        lock (Gate)
        {
            if (Requests.TryGetValue(key, out var existing))
            {
                existing.Epoch = _epoch; // lo volvieron a pedir → vuelve a ser prioritario
                return existing.Done.Task;
            }
            var request = new Request(uri, width, key) { Epoch = _epoch, Seq = ++_seq };
            Requests[key] = request;
            if (local)
                _ = Task.Run(() => RunAsync(request, queued: false)); // disco: no ocupa cupo de red
            else
            {
                Pending.Add(request);
                TrimPending();
                Pump();
            }
            return request.Done.Task;
        }
    }

    private static void Pump()
    {
        while (_running < MaxParallel && Pending.Count > 0)
        {
            var best = Pending[0];
            foreach (var candidate in Pending)
                if (candidate.Epoch > best.Epoch || (candidate.Epoch == best.Epoch && candidate.Seq < best.Seq))
                    best = candidate;
            Pending.Remove(best);
            _running++;
            _ = Task.Run(() => RunAsync(best, queued: true));
        }
    }

    /// <summary>Cola acotada: se descartan primero las peticiones de vistas viejas, nunca las de la actual.</summary>
    private static void TrimPending()
    {
        while (Pending.Count > MaxPending)
        {
            var worst = Pending[0];
            foreach (var candidate in Pending)
                if (candidate.Epoch < worst.Epoch || (candidate.Epoch == worst.Epoch && candidate.Seq > worst.Seq))
                    worst = candidate;
            if (worst.Epoch >= _epoch) return;
            Pending.Remove(worst);
            Requests.Remove(worst.Key);
            worst.Done.TrySetCanceled();
        }
    }

    private static async Task RunAsync(Request request, bool queued)
    {
        BitmapSource? image = null;
        try
        {
            image = await LoadAsync(request).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            if (image != null)
            {
                Memory[request.Key] = new WeakReference<BitmapSource>(image);
                if (Memory.Count > 6000)
                    foreach (var entry in Memory)
                        if (!entry.Value.TryGetTarget(out _)) Memory.TryRemove(entry.Key, out _);
            }
            lock (Gate)
            {
                Requests.Remove(request.Key);
                if (queued)
                {
                    _running--;
                    Pump();
                }
            }
            request.Done.TrySetResult(image);
        }
    }

    private static async Task<BitmapSource?> LoadAsync(Request request)
    {
        var thumb = ThumbPath(request.Key);
        if (File.Exists(thumb))
        {
            try
            {
                return Decode(await File.ReadAllBytesAsync(thumb).ConfigureAwait(false), 0);
            }
            catch { } // miniatura corrupta → se regenera
        }

        var bytes = await Downloads.GetOrAdd(request.Uri.AbsoluteUri, _ => DownloadAsync(request.Uri))
            .ConfigureAwait(false);
        return bytes is { Length: > 0 } ? MakeThumb(bytes, request.Width, thumb) : null;
    }

    private static async Task<byte[]?> DownloadAsync(Uri uri)
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return await Http.GetByteArrayAsync(uri).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound
                    or HttpStatusCode.Forbidden or HttpStatusCode.Gone)
                {
                    return null; // no existe: reintentar no ayuda
                }
                catch
                {
                    if (attempt < 2) await Task.Delay(600 * (attempt + 1)).ConfigureAwait(false);
                }
            }
            return null;
        }
        finally
        {
            Downloads.TryRemove(uri.AbsoluteUri, out _);
        }
    }

    /// <summary>Escala el original y persiste la miniatura; si ya es chico se guarda tal cual (conserva transparencia).</summary>
    private static BitmapSource MakeThumb(byte[] original, int width, string thumbPath)
    {
        int sourceWidth;
        using (var probe = new MemoryStream(original))
            sourceWidth = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation
                | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None)
                .Frames[0].PixelWidth;

        var shrink = sourceWidth > width;
        var image = Decode(original, shrink ? width : 0);
        try
        {
            Directory.CreateDirectory(ThumbDir);
            var temp = thumbPath + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllBytes(temp, shrink ? Encode(image) : original);
            File.Move(temp, thumbPath, overwrite: true);
        }
        catch { } // sin caché en disco la imagen igual se muestra
        return image;
    }

    private static BitmapSource Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = stream;
        if (width > 0) bitmap.DecodePixelWidth = width;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Encode(BitmapSource image)
    {
        BitmapEncoder encoder = HasTransparency(image)
            ? new PngBitmapEncoder()
            : new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static bool HasTransparency(BitmapSource image)
    {
        if (image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Pbgra32) return false;
        var stride = image.PixelWidth * 4;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);
        for (var index = 3; index < pixels.Length; index += 4)
            if (pixels[index] != 255) return true;
        return false;
    }

    /// <summary>Miniaturas viejas fuera del disco (los pósters son inmutables; 30 días alcanza).</summary>
    public static void PruneInBackground() => Task.Run(() =>
    {
        try
        {
            var limit = DateTime.UtcNow.AddDays(-30);
            foreach (var file in new DirectoryInfo(ThumbDir).EnumerateFiles())
                if (file.LastWriteTimeUtc < limit || file.Extension == ".tmp") file.Delete();
        }
        catch { }
    });

    private static string UrlKey(Uri uri) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).ToLowerInvariant();
    private static string ThumbPath(string key) => Path.Combine(ThumbDir, key + ".img");
}
