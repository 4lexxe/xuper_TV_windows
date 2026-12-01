using System.Security.Cryptography;
using System.Text;

namespace XuperCore;

/// <summary>
/// Headers de integridad: x-request-trace (uuid) + x-client-meta (md5(uuid+salt)).
/// Obligatorios en rutas /api/portalCore/ — sin ellos el server devuelve portal200001.
/// </summary>
public static class Trace
{
    public const string Salt = "213f24ac-14b7-4c03-a209-383ead1b014f";

    public static bool AppliesTo(string path)
    {
        var lower = path.ToLowerInvariant();
        return lower.Contains("/api/portalcore/") || lower.Contains("/dcs/");
    }

    public static (string TraceId, string Meta)? ForPath(string path)
    {
        if (!AppliesTo(path)) return null;
        var uuid = Guid.NewGuid().ToString();
        return (uuid, Md5Hex(uuid + Salt));
    }

    public static string Md5Hex(string input)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes(input));
        var sb = new StringBuilder(32);
        foreach (var b in bytes) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}
