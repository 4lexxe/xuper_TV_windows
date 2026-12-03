using System.Diagnostics;
using System.Text;

namespace XuperCore;

/// <summary>
/// Transporte vía curl.exe — necesario porque Cloudflare bloquea el fingerprint
/// TLS de .NET/Schannel (403 en todo POST), mientras que curl/python pasan.
/// curl.exe viene incluido en Windows 10+ (System32).
/// </summary>
public static class CurlTransport
{
    public static async Task<string> GetAsync(
        string url, IDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        var args = new StringBuilder("-s --max-time 15");
        if (headers != null)
            foreach (var (k, v) in headers)
                args.Append($" -H \"{k}: {v}\"");
        args.Append($" \"{url}\"");
        return await RunAsync(args.ToString(), null, ct);
    }

    public static async Task<string> PostAsync(
        string url, string body, IDictionary<string, string> headers, CancellationToken ct = default,
        string? proxy = null, IEnumerable<string>? resolves = null, int maxTimeSeconds = 20)
    {
        var args = new StringBuilder($"-s --max-time {maxTimeSeconds} -X POST");
        if (!string.IsNullOrEmpty(proxy))
            args.Append(" --connect-timeout 6");
        if (!string.IsNullOrEmpty(proxy))
            args.Append($" --proxy \"{proxy}\"");
        if (resolves != null)
            foreach (var r in resolves)
                args.Append($" --resolve \"{r}\"");
        var envResolve = Environment.GetEnvironmentVariable("XUPER_RESOLVE");
        if (!string.IsNullOrEmpty(envResolve))
            args.Append($" --resolve \"{envResolve}\"");
        foreach (var (k, v) in headers)
            args.Append($" -H \"{k}: {v}\"");
        args.Append(" --data-binary @-");
        args.Append($" \"{url}\"");
        return await RunAsync(args.ToString(), body, ct);
    }

    private static async Task<string> RunAsync(string arguments, string? body, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("curl.exe", arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (Environment.GetEnvironmentVariable("XUPER_DEBUG") == "1")
            Console.Error.WriteLine($"[curl args] {psi.Arguments[..Math.Min(400, psi.Arguments.Length)]}");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("no se pudo lanzar curl.exe");
        if (body != null)
        {
            await proc.StandardInput.WriteAsync(body);
            proc.StandardInput.Close();
        }
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (Environment.GetEnvironmentVariable("XUPER_DEBUG") == "1")
        {
            File.WriteAllText($"curlresp_{DateTime.Now:HHmmssfff}.txt", "args=" + psi.Arguments + "\nexit=" + proc.ExitCode + "\n" + stdout);
            Console.Error.WriteLine($"[resp len] {stdout.Length} exit {proc.ExitCode}");
        }
        if (string.IsNullOrEmpty(stdout))
        {
            var err = await proc.StandardError.ReadToEndAsync(ct);
            var detail = err.Length > 0 ? err[..Math.Min(200, err.Length)] : $"exit {proc.ExitCode}";
            throw new HttpRequestException($"curl falló ({detail})");
        }
        return stdout;
    }
}
