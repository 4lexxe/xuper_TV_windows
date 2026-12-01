using System.Text;
using Xunit;

namespace XuperCore.Tests;

/// <summary>
/// Puerta M0: codec byte-exacto.
/// Los vectores V1..V3 se generaron con una implementación INDEPENDIENTE en Python
/// (pycryptodome DES3-ECB + sun-b64 key derivation + hex-por-char), no con este código.
/// Cuando haya captura frida, añadir el vector real como caso extra (mismo formato).
/// </summary>
public class CodecTests
{
    private static readonly byte[] RealKey = Codec.EffectiveWireKey();
    private static readonly byte[] DecoyKey = Codec.DecoyKey();

    /// <summary>
    /// Vector de producción real (capturado con SSL hooks + MITM del portal):
    /// plaintext JSON → hex wire. Byte-exact match verificado el 2026-11-30.
    /// </summary>
    private const string ProdPlain =
        "{\"contentId\":\"3A50CCC20A58494E9E68B16DCD0124C0\",\"end\":50,\"portalCode\":\"masnew\"," +
        "\"rows\":10,\"start\":0,\"type\":\"0\",\"userId\":\"1008503390\",\"userToken\":\"1b7b53d0-9ddb-460f-9385-e12ee243e60b\"," +
        "\"loginType\":\"2\",\"appLanguage\":\"es\",\"apkVersion\":\"49920\",\"sysVersion\":\"2026-11-10 15:08:44_34_14_5.15.178+\"," +
        "\"appId\":\"com.android.msandroid\",\"hardwareInfo\":\"qcom\",\"model\":\"PJH110\",\"product\":\"PJH110\"," +
        "\"cpu\":\"arm64-v8a\",\"B29\":\"\",\"reserve1\":\"583442714b345572434a4d5769637461545a735936413d3d\"," +
        "\"deviceToken\":\"dU0d9c8JQjqGU0kg844Uh7:APA91bEn-7i5yDAo90YSd6pkTg8Zk30h52nkgcbN_LIyf_gjgQk6dwTDfftNY06WIVHLy1KbvLen90SegSy-5PTM61WTKiGxSU0HJvAImErIPspIqbxhsbg\"," +
        "\"sn\":\"3e6d6eb434f8a3ec5d3fc532edfd1a73\",\"drmId\":\"\",\"sdkVer\":34}";

    private const string ProdHex =
        "4735474b454e4976766967384939735961306a6641382b6d726f6d334836797a4647444e5348616a383669566f4873766e474d4734686952554c2f4567396a6e6b7a59676858785756774339586a38367047633457313344336e7a4153526d6b51627a5a" +
        "5264784c7a344561627843384b5a61792f326b702b3633695a592b6c4f6b3430313752496269313970506a4b4863495966596e77726276664c47316f5369712b3742526170686c6252496c4e2b4b68486a30596a6348384659447148763836624e4c3059" +
        "6c2f446e38682f6646473249706149784d79694254392f52326b61575a386a48792b627438553164552b66617737334e4464496f4b6e493352637a75584647446e5878334f4949524662474b4575526569774c6b4b4d78616d7964533545767876506b6d" +
        "30337249346f504f314437587956537a584e4a327736314e52524546344e4b6f556b524a596e4965307951363276687851717445324f68456c6c546a323667734d554f6c5a566c6e5044502b745168526964706c3637443734444768333471376e644b42" +
        "51654574705449454a4751552f546d4a4b383346374f64417169664735347979686b6836695a496d4d636e5142627a316442502b6b32395170444266645a456b706278456370464349765659615158444e72743631535473334b614f7453473262375049" +
        "796336627262724f4c55426e6632574a6c6a47315573566e563177537332646a7757477747434b72694d3046646166633461367a336d7175554c6c754c5a354254434b733971647244516b654d65646e31364a6d30332f6541436133367751734f6f7667" +
        "3063363332345757754f497257366b316a44674f6d4876397359446d664d4d7035694e4d424c6455326c412f395069766d316247744552594f6c384571387772654e2b6b51504f682f324c2b346849514b6d705738416d783363424c5441553437745458" +
        "475459442b4e4d72396b512b6d7a74502b3137386e434e6b647a6f7058513237443952677144486e494e453034504f4f4839456a4138792b7057492b70666c4c785658616e656275366a706f546e52756c342f4d7651324a317876697266462b65694f43" +
        "456b453663426d4c784d516a574849635a6c5a394845654a6650414659653848656f7a397363617736672b76326354552b2f5265574b666961713575594f654d43424d65357035724450507042654738646e304b56485a525268434d7645306a6664366f" +
        "58394868545136446a6d6f6a3277504871594b437151666562526b6d";

    [Fact]
    public void Keys_Are24Bytes()
    {
        Assert.Equal(24, RealKey.Length);
        Assert.Equal(24, DecoyKey.Length);
        // derivación exacta verificada contra tráfico de producción:
        Assert.Equal("db5ddfdb869cff5e1beffe1cd37fdadb4f7fdfcdde69dd5b", Convert.ToHexString(RealKey).ToLowerInvariant());
    }

    [Fact]
    public void SunBase64Decode_DoesNotSkipDashes()
    {
        // el decoder real NO ignora los '-': los mete como pem=-1 (63 en 6 bits)
        // → el UUID produce 27 bytes, no 24
        var bytes = Codec.SunBase64Decode("213f24ac-14b7-4c03-a209-383ead1b014f");
        Assert.Equal(27, bytes.Length);
    }

    [Fact]
    public void Encrypt_MatchesProductionCapture_ByteExact()
    {
        // LA puerta M0 real: encrypt(plaintext capturado) == wire hex capturado
        Assert.Equal(ProdHex, Codec.Encrypt(ProdPlain, RealKey));
    }

    [Fact]
    public void Decrypt_MatchesProductionCapture_ByteExact()
    {
        Assert.Equal(ProdPlain, Codec.Decrypt(ProdHex, RealKey));
    }

    [Theory]
    [InlineData("{}", "6a7643634839756973746f3d")]
    [InlineData("{\"a\":1}", "65644e6e31726c4a6352303d")]
    [InlineData("{\"userId\":\"u123\",\"userToken\":\"tok\"}",
        "2b566f30753233504e6c2b4648365761557539507642365234316c475037386a5546654e42684b79775735316c656754577455514e513d3d")]
    public void Encrypt_MatchesReferenceVectors(string json, string expectedHex)
    {
        Assert.Equal(expectedHex, Codec.Encrypt(json, RealKey));
    }

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("{\"userId\":\"u123\",\"userToken\":\"tok\",\"n\":12345,\"arr\":[1,2,3]}")]
    [InlineData("")]
    [InlineData("unicode: áéíóú ñ 漢字")]
    public void EncryptDecrypt_RoundTrips(string json)
    {
        var hex = Codec.Encrypt(json, RealKey);
        Assert.Equal(json, Codec.Decrypt(hex, RealKey));
    }

    [Fact]
    public void Encrypt_HexIsLowercaseTwoDigitsPerChar()
    {
        var hex = Codec.Encrypt("{\"a\":1}", RealKey);
        Assert.Equal(hex, hex.ToLowerInvariant());
        Assert.Equal(0, hex.Length % 2);
    }

    [Fact]
    public void Encrypt_RejectsNonMultipleOf8KeyLengths()
    {
        var provider = new MutableKeyProvider(RealKey);
        Assert.Throws<ArgumentException>(() => provider.Rotate(new byte[20]));
    }

    [Fact]
    public void Trace_MetaMatchesMd5Formula()
    {
        // MD5(uuid+salt) — verificamos formato y determinismo del Md5Hex
        var md5 = Trace.Md5Hex("test");
        Assert.Equal("098f6bcd4621d373cade4e832627b4f6", md5);
    }

    [Fact]
    public void Trace_AppliesOnlyToPortalCoreAndDcs()
    {
        Assert.NotNull(Trace.ForPath("/api/portalCore/v8/login"));
        Assert.NotNull(Trace.ForPath("/api/portalcore/getHome"));
        Assert.NotNull(Trace.ForPath("/dcs/auth"));
        Assert.Null(Trace.ForPath("/api/adserver/report"));
        Assert.Null(Trace.ForPath("/api/subs/terminal/metadata"));
    }

    [Fact]
    public void Trace_ProducesUuidAndMeta()
    {
        var t = Trace.ForPath("/api/portalCore/v8/login");
        Assert.NotNull(t);
        Assert.True(Guid.TryParse(t.Value.TraceId, out _));
        Assert.Equal(32, t.Value.Meta.Length);
        Assert.Equal(Trace.Md5Hex(t.Value.TraceId + Trace.Salt), t.Value.Meta);
    }
}
