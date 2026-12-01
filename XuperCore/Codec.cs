using System.Security.Cryptography;
using System.Text;

namespace XuperCore;

/// <summary>
/// Replica exacta del codec del cliente Android (fc.b / cc.j / fc.a / dc.a-dc.b):
///   cifrar   : hex( base64( 3DES-ECB-PKCS5( utf8(json) ) ) )
///   hex      = Integer.toHexString(char) por cada char del base64 — minúsculas,
///              SIN padding a 2 dígitos (el alfabeto b64 empieza en 0x2B, así que
///              en la práctica siempre salen 2 dígitos).
///   descifrar: hex→chars→base64→3DES→utf8.
///
/// Claves (fc.b / za/f.j0):
///   - La constante "2b494e53756c664c2f44465245733572" es un SEÑUELO: el interceptor
///     zb.c cancela cualquier request si la key sigue siendo esa.
///   - La key efectiva se fija en el arranque con la constante UUID
///     "213f24ac-14b7-4c03-a209-383ead1b014f", que pasada por el decoder sun.misc
///     (ignora chars fuera del alfabeto, i.e. los '-') produce exactamente 24 bytes.
///   - fc.b.c(newKey) permite rotación en runtime → IKeyProvider mutable.
/// </summary>
public interface IKeyProvider
{
    byte[] Current { get; }
    void Rotate(byte[] newKey);
    event Action<byte[]>? Rotated;
}

public sealed class MutableKeyProvider : IKeyProvider
{
    private volatile byte[] _current;
    public event Action<byte[]>? Rotated;

    public MutableKeyProvider(byte[] initial) => _current = initial;

    public byte[] Current => _current;

    public void Rotate(byte[] newKey)
    {
        if (newKey.Length is not (16 or 24))
            throw new ArgumentException("3DES key must be 16 or 24 bytes", nameof(newKey));
        _current = newKey;
        Rotated?.Invoke(newKey);
    }
}

public static class Codec
{
    /// <summary>Key señuelo embebida en el APK (fc.b.f11398a inicial). NUNCA llega al wire.</summary>
    public const string DecoyKeyConstant = "2b494e53756c664c2f44465245733572";

    /// <summary>Constante con la que la app rota la key en el arranque (za/f.j0 → fc.b.c).</summary>
    public const string EffectiveKeyConstant = "213f24ac-14b7-4c03-a209-383ead1b014f";

    private const string B64Alphabet =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    /// <summary>
    /// Réplica del clon de sun.misc.BASE64Decoder del APK (dc.a/ec.c).
    /// OJO — comportamiento REAL verificado contra tráfico de producción:
    /// los chars fuera del alfabeto NO se ignoran: se decodifica en átomos de 4
    /// sobre los chars crudos y el char inválido aporta 0xFF (-1) a la mezcla,
    /// cuyos 6 bits bajos equivalen a 63. Así el UUID "213f24ac-…" produce 27 bytes
    /// (no 24) y DESedeKeySpec usa los primeros 24.
    /// Validación: la clave resultante descifra/cifra byte-exacto el tráfico real.
    /// </summary>
    public static byte[] SunBase64Decode(string s)
    {
        var result = new List<byte>();
        for (var i = 0; i + 4 <= s.Length; i += 4)
        {
            int Pem(char c)
            {
                var idx = B64Alphabet.IndexOf(c);
                return idx >= 0 ? idx : 63; // 0xFF (pem miss) & 0x3F
            }
            var a = Pem(s[i]);
            var b = Pem(s[i + 1]);
            var c2 = Pem(s[i + 2]);
            var d = Pem(s[i + 3]);
            result.Add((byte)((a << 2) | (b >> 4)));
            result.Add((byte)((b << 4) | (c2 >> 2)));
            result.Add((byte)((c2 << 6) | d));
        }
        return result.ToArray();
    }

    /// <summary>Key con la que la app opera realmente en el wire (post-arranque).
    /// Verificada en producción: db5ddfdb869cff5e1beffe1cd37fdadb4f7fdfcdde69dd5b</summary>
    public static byte[] EffectiveWireKey()
    {
        var decoded = SunBase64Decode(EffectiveKeyConstant);
        var key = new byte[24];
        Array.Copy(decoded, key, 24); // DESedeKeySpec usa los primeros 24 bytes
        return key;
    }

    /// <summary>Key señuelo (solo referencia/tests).</summary>
    public static byte[] DecoyKey()
    {
        var decoded = SunBase64Decode(DecoyKeyConstant);
        var key = new byte[24];
        Array.Copy(decoded, key, 24);
        return key;
    }

    /// <summary>fc.b.b — cifra json y devuelve hex(b64(ct)) listo para el body.</summary>
    public static string Encrypt(string json, byte[] key)
    {
        using var tdes = TripleDES.Create();
        tdes.Key = key;
        tdes.Mode = CipherMode.ECB;
        tdes.Padding = PaddingMode.PKCS7;
        var plain = Encoding.UTF8.GetBytes(json);
        var ct = tdes.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length);
        var b64 = Convert.ToBase64String(ct);
        var sb = new StringBuilder(b64.Length * 2);
        foreach (var c in b64)
            sb.Append(((int)c).ToString("x")); // Integer.toHexString: minúsculas, sin padding
        return sb.ToString();
    }

    /// <summary>fc.b.a — descifra hex(b64(ct)) y devuelve el json claro.</summary>
    public static string Decrypt(string hex, byte[] key)
    {
        if (hex.Length % 2 != 0)
            throw new ArgumentException("hex length must be even", nameof(hex));
        var chars = new StringBuilder(hex.Length / 2);
        for (var i = 0; i < hex.Length; i += 2)
            chars.Append((char)Convert.ToByte(hex.Substring(i, 2), 16));
        var ct = Convert.FromBase64String(chars.ToString());
        using var tdes = TripleDES.Create();
        tdes.Key = key;
        tdes.Mode = CipherMode.ECB;
        tdes.Padding = PaddingMode.PKCS7;
        var plain = tdes.CreateDecryptor().TransformFinalBlock(ct, 0, ct.Length);
        return Encoding.UTF8.GetString(plain);
    }
}
