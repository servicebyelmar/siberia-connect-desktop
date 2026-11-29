using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SiberiaConnect;

/// <summary>
/// 1.10.0: «Автовыбор» помнит, через какой узел в этой сети уже прошёл трафик.
/// Сеть различаем без новых разрешений: тип адаптера + шлюз + подсеть (имя Wi-Fi не нужно). Не удалось определить — null,
/// и действует прежний алгоритм; общей записи «для неизвестных сетей» нет. Запись — GUID узла, а не позиция в списке.
/// </summary>
internal static class NetKey
{
    private static readonly string[] Virtual = { "wintun", "sing-box", "tap-", "tap ", "vpn", "siberia", "wiresock", "wireguard", "loopback", "pseudo" };   // только VPN/туннельные адаптеры; сетевая карта виртуальной машины (Hyper-V, VMware) — обычная сеть

    /// <summary>Ключ по данным сети; null — определить нельзя (нет шлюза или подсети, неизвестный тип).</summary>
    public static string Make(string kind, string gateway, string subnet)
    {
        if (kind is not ("wifi" or "eth" or "cell")) return null;
        if (string.IsNullOrWhiteSpace(gateway) || string.IsNullOrWhiteSpace(subnet)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}|{gateway}|{subnet}"));
        return kind + "-" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private static bool IsVirtual(NetworkInterface n)
    {
        var s = (n.Name + " " + n.Description).ToLowerInvariant();
        return Virtual.Any(s.Contains) || n.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Loopback;
    }

    private static string KindOf(NetworkInterface n) => n.NetworkInterfaceType switch
    {
        NetworkInterfaceType.Wireless80211 => "wifi",
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "eth",
        NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Ppp => "cell",
        _ => null
    };

    /// <summary>Подсеть адреса: «192.168.1.0/24».</summary>
    public static string Subnet(IPAddress ip, int prefix)
    {
        var b = ip.GetAddressBytes();
        var left = prefix;
        for (var i = 0; i < b.Length; i++)
        {
            var keep = Math.Clamp(left, 0, 8);
            b[i] = (byte)(b[i] & (0xFF << (8 - keep)));
            left -= 8;
        }
        return new IPAddress(b) + "/" + prefix;
    }

    /// <summary>Физическая сеть, через которую сейчас идёт интернет (адаптеры VPN/TUN пропускаем). null — не определить.</summary>
    public static string Current()
    {
        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && !IsVirtual(n) && KindOf(n) != null)
                .ToList();
            // сначала адаптер, которым ОС реально выходит наружу (если это не виртуальный адаптер VPN)
            NetworkInterface pick = null;
            try
            {
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53));
                var local = (s.LocalEndPoint as IPEndPoint)?.Address;
                pick = nics.FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local)));
            }
            catch { }
            foreach (var n in pick != null ? new[] { pick }.Concat(nics) : nics)
            {
                var p = n.GetIPProperties();
                var gw = p.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                                                 && !g.Address.Equals(IPAddress.Any))?.Address;
                var ua = p.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                if (gw == null || ua == null) continue;
                return Make(KindOf(n), gw.ToString(), Subnet(ua.Address, ua.PrefixLength));
            }
        }
        catch (Exception ex) { Log.Write("netkey: " + ex.Message); }
        return null;
    }
}

internal static class NodeMemory
{
    private const int MaxNetworks = 20;

    /// <summary>Запомненный для сети узел из текущего списка: по GUID, а если ссылка узла сменилась — по имени (только единственное совпадение). null — нет записи или узла больше нет.</summary>
    public static ServerItem Recall(AppState st, string key, IEnumerable<ServerItem> servers)
    {
        if (key == null) return null;
        NetNodeItem e;
        lock (st.NetNodes) e = st.NetNodes.FirstOrDefault(x => x.Key == key);
        if (e == null) return null;
        var list = servers.ToList();
        var byGuid = list.FirstOrDefault(s => s.Guid == e.Guid);
        if (byGuid != null) return byGuid;
        // GUID сменился: по названию — только если в текущей подписке ровно один узел с таким названием; иначе обычный автовыбор
        if (string.IsNullOrEmpty(e.Name)) return null;
        var same = list.Where(s => s.Name == e.Name).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    /// <summary>Есть ли запись для сети (для проверок и тестов).</summary>
    public static string RecallGuid(AppState st, string key)
    {
        if (key == null) return null;
        lock (st.NetNodes) return st.NetNodes.FirstOrDefault(x => x.Key == key)?.Guid is { Length: > 0 } g ? g : null;
    }

    /// <summary>Запомнить узел для сети; старые сети вытесняются (последняя использованная — в конце списка).</summary>
    public static void Remember(AppState st, string key, string guid, string name, Action save = null)
    {
        if (key == null || string.IsNullOrEmpty(guid)) return;
        lock (st.NetNodes)
        {
            st.NetNodes.RemoveAll(x => x.Key == key);
            st.NetNodes.Add(new NetNodeItem { Key = key, Guid = guid, Name = name ?? "" });
            if (st.NetNodes.Count > MaxNetworks) st.NetNodes.RemoveRange(0, st.NetNodes.Count - MaxNetworks);
        }
        (save ?? st.Save)();
    }

    public static void Forget(AppState st, string key, Action save = null)
    {
        if (key == null) return;
        int n;
        lock (st.NetNodes) n = st.NetNodes.RemoveAll(x => x.Key == key);
        if (n > 0) (save ?? st.Save)();
    }
}
