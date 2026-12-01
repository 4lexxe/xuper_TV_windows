using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace XuperApp;

/// <summary>
/// Traversal NAT para la sala "Ver con amigos" desde redes distintas:
///   1. UPnP IGD (SSDP) → AddPortMapping TCP → el guest entra por la IP pública.
///   2. Si el router no responde, al menos se detecta la IP pública para que el
///      usuario redireccione el puerto a mano o use una VPN (Tailscale, etc.).
/// Sin dependencias nativas: SSDP por UDP multicast + acciones SOAP por HTTP.
/// </summary>
internal static class NatTraversal
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>IP pública vista desde internet (null si no hay salida).</summary>
    public static async Task<string?> PublicIpAsync(CancellationToken ct)
    {
        foreach (var url in new[] { "https://api.ipify.org", "https://ifconfig.me/ip", "https://icanhazip.com" })
        {
            try
            {
                var text = (await Http.GetStringAsync(url, ct).ConfigureAwait(false)).Trim();
                if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    return text;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Intenta mapear el puerto TCP en el router vía UPnP y devuelve la IP pública.
    /// Null si el router no tiene IGD o rechaza el mapeo.
    /// </summary>
    public static async Task<string?> TryOpenPortAsync(int port, CancellationToken ct)
    {
        try
        {
            var localIp = LocalIPv4();
            if (localIp == null) return null;
            var gateway = await DiscoverGatewayAsync(ct).ConfigureAwait(false);
            if (gateway == null) return null;
            var (controlUrl, serviceType) = await FindPortServiceAsync(gateway, ct).ConfigureAwait(false);
            if (controlUrl == null) return null;

            var mapped = await SoapAsync(controlUrl, serviceType!, "AddPortMapping", ct,
                ("NewRemoteHost", ""),
                ("NewExternalPort", port.ToString()),
                ("NewProtocol", "TCP"),
                ("NewInternalPort", port.ToString()),
                ("NewInternalClient", localIp.ToString()),
                ("NewEnabled", "1"),
                ("NewPortMappingDescription", "Xuper Watch Room"),
                ("NewLeaseDuration", "0")).ConfigureAwait(false);
            if (!mapped) return null;

            var external = await ExternalAddressAsync(controlUrl, serviceType!, ct).ConfigureAwait(false);
            return external ?? await PublicIpAsync(ct).ConfigureAwait(false);
        }
        catch { return null; }
    }

    /// <summary>Elimina el mapeo previamente creado (mejor esfuerzo).</summary>
    public static async Task ClosePortAsync(int port, CancellationToken ct)
    {
        try
        {
            var gateway = await DiscoverGatewayAsync(ct).ConfigureAwait(false);
            if (gateway == null) return;
            var (controlUrl, serviceType) = await FindPortServiceAsync(gateway, ct).ConfigureAwait(false);
            if (controlUrl == null) return;
            await SoapAsync(controlUrl, serviceType!, "DeletePortMapping", ct,
                ("NewRemoteHost", ""), ("NewExternalPort", port.ToString()), ("NewProtocol", "TCP"))
                .ConfigureAwait(false);
        }
        catch { }
    }

    private static IPAddress? LocalIPv4() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(a => a.OperationalStatus == OperationalStatus.Up &&
                a.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .Select(a => a.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    /// <summary>SSDP M-SEARCH → URL de la descripción del primer IGD que responda.</summary>
    private static async Task<Uri?> DiscoverGatewayAsync(CancellationToken ct)
    {
        const string search =
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
        var request = Encoding.ASCII.GetBytes(search);
        using var udp = new UdpClient { EnableBroadcast = true, MulticastLoopback = false };
        udp.Client.ReceiveTimeout = 3000;
        var endpoint = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        var deadline = Environment.TickCount64 + 2800;
        await udp.SendAsync(request, endpoint, ct).ConfigureAwait(false);
        await udp.SendAsync(request, endpoint, ct).ConfigureAwait(false);
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                var remaining = (int)Math.Max(200, deadline - Environment.TickCount64);
                var reply = await udp.ReceiveAsync(ct).AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(remaining), ct).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(reply.Buffer);
                var match = Regex.Match(text, @"LOCATION:\s*(\S+)", RegexOptions.IgnoreCase);
                if (match.Success && Uri.TryCreate(match.Groups[1].Value.Trim(), UriKind.Absolute, out var location))
                    return location;
            }
            catch (TimeoutException) { }
        }
        return null;
    }

    /// <summary>Busca el controlURL de WANIPConnection/WANPPPConnection en la descripción.</summary>
    private static async Task<(Uri? ControlUrl, string? ServiceType)> FindPortServiceAsync(Uri description, CancellationToken ct)
    {
        var xml = await Http.GetStringAsync(description, ct).ConfigureAwait(false);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "urn:schemas-upnp-org:device-1-0";
        foreach (var service in doc.Descendants(ns + "service"))
        {
            var type = service.Element(ns + "serviceType")?.Value ?? "";
            if (!type.Contains("WANIPConnection") && !type.Contains("WANPPPConnection")) continue;
            var control = service.Element(ns + "controlURL")?.Value;
            if (control == null) continue;
            return (new Uri(description, control), type);
        }
        return (null, null);
    }

    private static async Task<bool> SoapAsync(Uri controlUrl, string serviceType, string action,
        CancellationToken ct, params (string Name, string Value)[] args)
    {
        var body = new StringBuilder()
            .Append("<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ")
            .Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:")
            .Append(action).Append(" xmlns:u=\"").Append(serviceType).Append("\">");
        foreach (var (name, value) in args)
            body.Append('<').Append(name).Append('>').Append(System.Security.SecurityElement.Escape(value))
                .Append("</").Append(name).Append('>');
        body.Append("</u:").Append(action).Append("></s:Body></s:Envelope>");

        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl);
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");
        request.Content = new StringContent(body.ToString(), Encoding.UTF8, "text/xml");
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    private static async Task<string?> ExternalAddressAsync(Uri controlUrl, string serviceType, CancellationToken ct)
    {
        var body = $"""
            <?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:GetExternalIPAddress xmlns:u="{serviceType}"/></s:Body></s:Envelope>
            """;
        using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl);
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#GetExternalIPAddress\"");
        request.Content = new StringContent(body, Encoding.UTF8, "text/xml");
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var match = Regex.Match(xml, @"<NewExternalIPAddress>([^<]+)</NewExternalIPAddress>", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
