namespace XuperCore;

/// <summary>
/// Equivalente a ib.c/ib.d + v2.a + jb.a(DomainCache):
/// cada servicio lógico (portal, epg, upgrade, notice, ad, bigbee, gslb, h5…)
/// tiene par main/backup. La resolución devuelve DomainInfo{First, Second, Type}:
///   type 2 = dominio de lista remota/prefs, 1 = spare remota, 0 = baked.
///
/// En la app los baked están cifrados y en este build rotos; los reales llegan por
/// DomainCache (server-pushed). En el cliente: los pares viven en domains.json
/// (equivalente al prefs), editable a mano y sobrescribible por config/get.
/// El failover main↔backup lo hace PortalClient por llamada (onErrorResumeNext).
/// </summary>
public sealed record DomainInfo(string First, string Second, int Type);

public sealed class DomainResolver
{
    private readonly Dictionary<string, (string Main, string Backup)> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _persistPath;

    public DomainResolver(string persistPath)
    {
        _persistPath = persistPath;
        Load();
    }

    public DomainInfo Resolve(string serviceKey)
    {
        if (_map.TryGetValue(serviceKey, out var p))
            return new DomainInfo(p.Main, string.IsNullOrEmpty(p.Backup) ? p.Main : p.Backup, 0);
        return new DomainInfo("", "", 0);
    }

    /// <summary>Server-pushed override (equivalente a jb.a.d → DomainCache).</summary>
    public void SetOverride(string serviceKey, string main, string backup)
    {
        _map[serviceKey] = (main, backup);
        Save();
    }

    private void Load()
    {
        if (!File.Exists(_persistPath)) return;
        var json = System.Text.Json.JsonSerializer
            .Deserialize<Dictionary<string, string[]>>(File.ReadAllText(_persistPath));
        if (json == null) return;
        foreach (var (k, v) in json)
            _map[k] = (v.ElementAtOrDefault(0) ?? "", v.ElementAtOrDefault(1) ?? "");
    }

    private void Save()
    {
        var json = _map.ToDictionary(k => k.Key, v => new[] { v.Value.Main, v.Value.Backup });
        File.WriteAllText(_persistPath,
            System.Text.Json.JsonSerializer.Serialize(json, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
