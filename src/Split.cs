namespace SiberiaConnect;

/// <summary>Сплит-туннелирование: домены и приложения, которые идут мимо VPN («в обход») или только через VPN («через туннель»).</summary>
internal sealed class SplitCfg
{
    public bool Only;                                        // true — только перечисленное идёт через VPN
    public string[] XrayDomains = Array.Empty<string>();     // domain:example.com — для правил Xray
    public string[] Suffixes = Array.Empty<string>();        // example.com — для правил sing-box
    public string[] Apps = Array.Empty<string>();            // telegram.exe — для правил sing-box (режим «Весь компьютер»)
    public bool Any => XrayDomains.Length > 0 || Apps.Length > 0;
}

internal static class Split
{
    private const int MaxItems = 200;

    /// <summary>IP DNS-сервера по коду настройки (в режиме «Весь компьютер»).</summary>
    public static string DnsIp(string key) => key switch
    {
        "google" => "8.8.8.8",
        "adguard" => "94.140.14.14",
        "quad9" => "9.9.9.9",
        _ => "1.1.1.1"
    };

    public static SplitCfg From(AppState st)
    {
        var domains = (st.SplitDomains ?? new List<string>()).Select(CleanDomain).Where(d => d.Length > 0).Distinct().Take(MaxItems).ToArray();
        var apps = (st.SplitApps ?? new List<string>()).Select(CleanApp).Where(a => a.Length > 0).Distinct().Take(MaxItems).ToArray();
        return new SplitCfg
        {
            Only = st.SplitOnly,
            XrayDomains = domains.Select(d => "domain:" + d).ToArray(),
            Suffixes = domains,
            Apps = apps
        };
    }

    public static string CleanDomain(string raw)
    {
        var d = (raw ?? "").Trim().ToLowerInvariant();
        if (d.Length == 0) return "";
        var i = d.IndexOf("://", StringComparison.Ordinal);
        if (i >= 0) d = d[(i + 3)..];
        var slash = d.IndexOfAny(new[] { '/', '?', '#' });
        if (slash >= 0) d = d[..slash];
        var colon = d.IndexOf(':');
        if (colon >= 0) d = d[..colon];
        d = d.Trim('.', '*', ' ');
        if (d.StartsWith("domain:", StringComparison.Ordinal)) d = d["domain:".Length..];
        if (d.StartsWith("full:", StringComparison.Ordinal)) d = d["full:".Length..];
        if (d.Length == 0 || d.Contains(' ') || !d.Contains('.')) return "";
        return d;
    }

    public static string CleanApp(string raw)
    {
        var a = (raw ?? "").Trim();
        if (a.Length == 0) return "";
        var cut = a.LastIndexOfAny(new[] { '\\', '/' });
        if (cut >= 0) a = a[(cut + 1)..];
        if (!a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) a += ".exe";
        return a.ToLowerInvariant();
    }
}
