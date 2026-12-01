using System.IO;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;

namespace XuperApp;

/// <summary>
/// Fotogramas reales por episodio. El portal no entrega stills (posterList vacío),
/// así que se captura un frame del propio stream con una segunda instancia de
/// libVLC renderizando a una ventana fuera de pantalla (TakeSnapshot necesita vout real).
/// </summary>
internal static class EpisodeThumbs
{
    private static LibVLC? _vlc;
    private static MediaPlayer? _mp;
    private static HwndSource? _host;
    private static bool _initFailed;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XuperPC", "epstills");

    private static string PathFor(string contentId) => Path.Combine(Dir, contentId + ".png");

    internal static void Log(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "XuperPC", "epthumbs.log"), $"{DateTime.Now:HH:mm:ss.fff} {msg}\n");
        }
        catch { }
    }

    /// <summary>Debe llamarse en el hilo de UI (HwndSource).</summary>
    public static void EnsureInit()
    {
        if (_mp != null || _initFailed) return;
        try
        {
            _vlc = new LibVLC("--no-audio", "--no-video-title-show");
            _host = new HwndSource(new HwndSourceParameters("xuper-eps")
            {
                Width = 4, Height = 4,
                PositionX = -32000, PositionY = -32000,
                WindowStyle = unchecked((int)0x84000000) // WS_POPUP | WS_DISABLED
            });
            _mp = new MediaPlayer(_vlc) { Hwnd = _host.Handle };
            Log("init ok");
        }
        catch (Exception ex) { _initFailed = true; Log($"init FAIL {ex.Message}"); }
    }

    public static BitmapImage? LoadCached(string contentId)
    {
        var path = PathFor(contentId);
        if (!File.Exists(path)) return null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(path);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    /// <summary>Reproduce el stream oculto y guarda un fotograma en `position` (0-1; la mitad = 0.5).</summary>
    public static async Task<string?> CaptureAsync(string url, string contentId, CancellationToken ct,
        double position = 0.5)
    {
        var path = PathFor(contentId);
        if (File.Exists(path)) return path;
        await Gate.WaitAsync(ct);
        try
        {
            if (_mp == null || _vlc == null) return null;
            using var media = new Media(_vlc, url, FromType.FromLocation);
            media.AddOption(":network-caching=800");
            if (!_mp.Play(media)) { Log($"play FAIL {contentId}"); return null; }

            var waited = 0;
            while (_mp.State != VLCState.Playing && waited < 8000)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(150, ct);
                waited += 150;
            }
            if (_mp.State != VLCState.Playing) { Log($"no playing {contentId} state={_mp.State}"); return null; }

            // los .ts sin índice no aceptan set_time/start-time — Position sí funciona
            // (VLC estima el offset en bytes y pide el rango HTTP al CDN)
            _mp.Position = (float)Math.Clamp(position, 0.05, 0.95);
            await Task.Delay(1200, ct);
            Directory.CreateDirectory(Dir);
            // TakeSnapshot escribe asíncrono y a veces el primer intento cae antes
            // de que el vout tenga frame post-seek — reintentar hasta ~6s
            var attempts = 0;
            while (!File.Exists(path) && attempts < 8)
            {
                _mp.TakeSnapshot(0, path, 320, 180);
                await Task.Delay(700, ct);
                attempts++;
            }
            var exists = File.Exists(path);
            Log($"snap {contentId} exists={exists} tries={attempts} state={_mp.State}");
            return exists ? path : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log($"cap ex {contentId} {ex.GetType().Name} {ex.Message}"); return null; }
        finally
        {
            try
            {
                if (_mp is { } player) await Task.Run(player.Stop);
            }
            catch { }
            Gate.Release();
        }
    }
}
