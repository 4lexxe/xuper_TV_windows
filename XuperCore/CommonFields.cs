using System.Text.Json.Nodes;

namespace XuperCore;

/// <summary>
/// Los 16 campos comunes inyectados en todo POST al portal.
/// Defaults = valores REALES de producción capturados (ver ANALISIS.md).
/// </summary>
public sealed record DeviceProfile
{
    public string LoginType { get; init; } = "2";
    public string AppLanguage { get; init; } = "es";
    public string ApkVersion { get; init; } = "49920";
    public string SysVersion { get; init; } = "2026-11-10 15:08:44_34_14_5.15.178+";
    public string AppId { get; init; } = "com.android.msandroid";
    public string HardwareInfo { get; init; } = "qcom";
    public string Model { get; init; } = "PJH110";
    public string Product { get; init; } = "PJH110";
    public string Cpu { get; init; } = "arm64-v8a";
    public string B29 { get; init; } = "";
    public string Reserve1 { get; init; } = "583442714b345572434a4d5769637461545a735936413d3d";
    public string PortalCode { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public string Sn { get; set; } = "";
    public string DrmId { get; init; } = "";
    public int SdkVer { get; init; } = 34;

    public static DeviceProfile Production => new();
}

public static class CommonFields
{
    /// <summary>Inyecta los 16 campos en el JSON de la request (muta el objeto). Replica zb.b.a().</summary>
    public static void Inject(JsonObject body, DeviceProfile device)
    {
        body["loginType"] = device.LoginType;
        body["appLanguage"] = device.AppLanguage;
        body["apkVersion"] = device.ApkVersion;
        body["sysVersion"] = device.SysVersion;
        body["appId"] = device.AppId;
        body["hardwareInfo"] = device.HardwareInfo;
        body["model"] = device.Model;
        body["product"] = device.Product;
        body["cpu"] = device.Cpu;
        body["B29"] = device.B29;
        body["reserve1"] = device.Reserve1;
        body["portalCode"] = device.PortalCode;
        body["deviceToken"] = device.DeviceToken;
        body["sn"] = device.Sn;
        body["drmId"] = device.DrmId;
        body["sdkVer"] = device.SdkVer;
    }
}
