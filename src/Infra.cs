using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace SiberiaConnect;

internal static class AppInfo
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
    public static readonly string Version = GetVersion();

    private static string GetVersion()
    {
        var v = typeof(AppInfo).Assembly.GetName().Version;
        return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static Stream Resource(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(name);

    public static string ResourceText(string name)
    {
        using var s = Resource(name);
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    public static Bitmap LoadBitmap()
    {
        try
        {
            using var s = Resource("app.ico");
            using var ic = new Icon(s, 256, 256);
            return ic.ToBitmap();
        }
        catch { return null; }
    }

    public static Icon LoadIcon(bool on)
    {
        try
        {
            using var s = Resource("wolf/wolf_first.jpg");
            using var bmp = new Bitmap(s);
            var handle = bmp.GetHicon();
            using var source = Icon.FromHandle(handle);
            var copy = new Icon(source, new Size(32, 32));
            DestroyIcon(handle);
            return copy;
        }
        catch
        {
            try
            {
                using var s = Resource(on ? "app.ico" : "app_off.ico");
                return new Icon(s);
            }
            catch { return SystemIcons.Application; }
        }
    }
}

/// <summary>
/// 1.6.0: экземпляр для тестов рядом со стабильной версией. Задаётся ключом <c>--instance id</c> или переменной SC_INSTANCE
/// (id — a-z, 0-9, «-», до 16 знаков). Без него всё как раньше: общий профиль, общий мьютекс — иначе обновление
/// 1.5.1 → 1.6.0 не заметит запущенную копию.
/// С id: свой профиль (%LOCALAPPDATA%\SiberiaConnect.id), своё имя мьютекса и события, а системные действия запрещены:
/// прокси Windows, автозапуск, повышение прав, cleanup, recovery, сторож, обновление/установщик и режим «Весь компьютер» (TUN).
/// Запускать экземпляр нужно из своей папки, не из каталога стабильной установки: движки определяются по пути core\.
/// </summary>
internal static class AppInstance
{
    public static readonly string Id;
    public static readonly string Error;   // не null — id задан неверно; Main завершает работу до любых действий
    public static bool Active => Id.Length > 0;
    public static string MutexName => "SiberiaConnect.SingleInstance.v1" + (Active ? "." + Id : "");
    public static string ShowEventName => "SiberiaConnect.Show.v1" + (Active ? "." + Id : "");

    static AppInstance()
    {
        var raw = FromArgs() ?? Environment.GetEnvironmentVariable("SC_INSTANCE");
        if (string.IsNullOrEmpty(raw)) { Id = ""; return; }
        if (System.Text.RegularExpressions.Regex.IsMatch(raw, "^[a-z0-9-]{1,16}$")) { Id = raw; return; }
        // неверный id не должен молча превратиться в общий профиль: остаёмся «изолированными» и просим Main выйти
        Id = "invalid";
        Error = "Неверный идентификатор экземпляра (допустимо a-z, 0-9 и «-», до 16 знаков)";
    }

    private static string FromArgs()
    {
        var a = Environment.GetCommandLineArgs();
        for (var i = 1; i < a.Length; i++)
        {
            if (a[i] == "--instance") return i + 1 < a.Length ? a[i + 1] : "";
            if (a[i].StartsWith("--instance=", StringComparison.Ordinal)) return a[i].Substring("--instance=".Length);
        }
        return null;
    }

    /// <summary>Папка данных: общая, а для экземпляра — своя (SC_DATA_ROOT, если задан, заменяет %LOCALAPPDATA%).</summary>
    public static string DataDir()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Active) return Path.Combine(root, "SiberiaConnect");
        var custom = Environment.GetEnvironmentVariable("SC_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(custom)) root = Path.GetFullPath(custom);
        return Path.Combine(root, "SiberiaConnect." + Id);
    }

    /// <summary>
    /// true — запрос к этому хосту запрещён режимом экземпляра. Разрешён только loopback (SC_API_BASE для тестов):
    /// пустой профиль экземпляра не должен ничего регистрировать на боевом сервере. Без экземпляра всегда false.
    /// </summary>
    public static bool DenyRemote(string what, string host)
    {
        if (!Active) return false;
        var h = (host ?? "").Trim('[', ']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(h, out var ip) && System.Net.IPAddress.IsLoopback(ip))) return false;
        Log.Write($"instance {Id}: запрещён запрос к {host} — {what}");
        return true;
    }

    /// <summary>true — действие запрещено режимом экземпляра (в лог пишется, что именно пропущено).</summary>
    public static bool Forbid(string what)
    {
        if (!Active) return false;
        Log.Write("instance " + Id + ": запрещено — " + what);
        return true;
    }
}

internal static class Paths
{
    public static readonly string Data = AppInstance.DataDir();
    public static readonly string Logs = Path.Combine(Data, "logs");
    public static readonly string StateFile = Path.Combine(Data, "state.json");      // старый формат (до 1.0.1)
    public static readonly string StateDat = Path.Combine(Data, "state.dat");        // зашифрован DPAPI
    public static readonly string StateBak = Path.Combine(Data, "state.bak");        // 1.1.0: запасная копия state.dat (тоже DPAPI)
    public static readonly string Session = Path.Combine(Data, "session.lock");      // 1.1.0: «VPN включён» — для сторожа
    public static readonly string CoreConfig = Path.Combine(Data, "core-config.json");
    public static readonly string WebData = Path.Combine(Data, "WebView2");
    public static readonly string AppDir = AppContext.BaseDirectory;
    public static readonly string CoreDir = Path.Combine(AppDir, "core");
    public static readonly string Xray = Path.Combine(CoreDir, "xray.exe");
    public static readonly string SingBox = Path.Combine(CoreDir, "sing-box.exe");
    public static readonly string TunConfig = Path.Combine(Data, "tun-config.json");
    public static readonly string TunOwner = Path.Combine(Data, "tun.owner");           // 1.6.0: чей адаптер «Весь компьютер» (путь установки), см. Recovery
    public static readonly string PendingLogin = Path.Combine(Data, "login.pending");   // link_v1: код входа из ссылки бота

    static Paths()
    {
        try
        {
            Directory.CreateDirectory(Data);
            Directory.CreateDirectory(Logs);
        }
        catch { }
    }
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(string msg) => Append("app.log", msg);
    public static void Core(string msg) => Append("core.log", msg);

    private static void Append(string file, string msg)
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(Paths.Logs, file);
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 1_000_000)
                {
                    var old = Path.Combine(Paths.Logs, Path.GetFileNameWithoutExtension(file) + ".old.log");
                    File.Copy(path, old, true);
                    File.Delete(path);
                }
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch { }
    }
}

public sealed class ServerItem
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uri { get; set; } = "";
}

public sealed class NetNodeItem
{
    public string Key { get; set; } = "";
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";   // GUID узла — хеш его ссылки и меняется при смене параметров на сервере; имя остаётся прежним
}

public sealed class AppState
{
    public string SubUrl { get; set; } = "";
    public List<ServerItem> Servers { get; set; } = new();
    public string Selected { get; set; } = "";
    public DateTime LastUpdate { get; set; }
    public bool AutoStart { get; set; }
    public bool TunMode { get; set; }   // 1.0.2: «Весь компьютер»
    public string Backdrop { get; set; } = WindowFx.Mica;   // 1.1.0: mica | acrylic | off
    public bool AutoSelect { get; set; } = true;            // 1.2.0: «Северное Сияние (Авто)» — по умолчанию
    public bool AutoUpdate { get; set; } = true;            // 1.4.0: тихое автообновление — по умолчанию включено
    public List<NetNodeItem> NetNodes { get; set; } = new();   // 1.10.0: узел «Автовыбора», через который в этой сети шёл трафик (старые состояния без поля читаются как пустой список)
    public string InstallSecret { get; set; } = "";         // 1.3.0: секрет установки (вход без Telegram)
    public string AuthToken { get; set; } = "";             // 1.3.0: общий вход приложения и кабинета
    public bool AutoRegDone { get; set; }
    public bool TokenFromInstall { get; set; }              // 1.3.0: вход получен по секрету установки (а не из кабинета)                   // 1.3.0: автовход уже пробовали — повторно не создаём аккаунт
    public string LoginCode { get; set; } = "";             // 1.3.0: код доступа SC-… (показывается в меню)
    public string DeadToken { get; set; } = "";             // 1.5.0: последний отозванный токен — страница не может вернуть его обратно
    public string DeviceId { get; set; } = "";              // 1.6.0: закреплённый идентификатор ПК (см. Device.Resolve)
    public bool SplitOnly { get; set; }                     // 1.7.0: сплит-туннель — false «в обход туннеля», true «через туннель»
    public List<string> SplitDomains { get; set; } = new(); // 1.7.0: домены-исключения
    public List<string> SplitApps { get; set; } = new();    // 1.7.0: приложения-исключения (режим «Весь компьютер»)
    public string Dns { get; set; } = "cf";                 // 1.7.0: DNS в туннеле — cf | google | adguard | quad9
    public bool BlockQuic { get; set; } = true;             // 1.7.0: отклонять QUIC (UDP 443)

    // Настройки прокси Windows до включения VPN (чтобы вернуть как было)
    public bool ProxySaved { get; set; }
    public int PrevProxyEnable { get; set; }
    public string PrevProxyServer { get; set; } = "";
    public string PrevProxyOverride { get; set; } = "";
    public string OurProxy { get; set; } = "";

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };
    private static readonly object Gate = new();

    // sec_v4: состояние (ссылка подписки, серверы) шифруется DPAPI — прочитать может только этот пользователь Windows
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SiberiaConnect.state.v1");

    public static AppState Load()
    {
        // 1.1.0: основной файл, а если он повреждён или пропал — запасная копия
        foreach (var (path, isBak) in new[] { (Paths.StateDat, false), (Paths.StateBak, true) })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                var st = JsonSerializer.Deserialize<AppState>(Encoding.UTF8.GetString(raw), Opts);
                if (st == null) continue;
                st.Servers ??= new List<ServerItem>();
                st.Backdrop = WindowFx.Normalize(st.Backdrop);
                if (isBak)
                {
                    Log.Write("state: state.dat повреждён или пропал — настройки восстановлены из state.bak");
                    st.Save();
                }
                return st;
            }
            catch (Exception ex) { Log.Write($"state load ({Path.GetFileName(path)}): {ex.Message}"); }
        }
        try
        {
            if (File.Exists(Paths.StateFile))
            {
                var st = JsonSerializer.Deserialize<AppState>(File.ReadAllText(Paths.StateFile), Opts);
                if (st != null)
                {
                    st.Servers ??= new List<ServerItem>();
                    st.Save();
                    try { File.Delete(Paths.StateFile); } catch { }
                    return st;
                }
            }
        }
        catch (Exception ex) { Log.Write("state load: " + ex.Message); }
        return new AppState();
    }

    public void Save()
    {
        try
        {
            lock (Gate)
            {
                var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, Opts)), Entropy,
                    DataProtectionScope.CurrentUser);
                var tmp = Paths.StateDat + ".tmp";
                File.WriteAllBytes(tmp, data);
                File.Move(tmp, Paths.StateDat, true);
                // 1.1.0: запасная копия только что записанных (заведомо целых) данных
                var bakTmp = Paths.StateBak + ".tmp";
                File.WriteAllBytes(bakTmp, data);
                File.Move(bakTmp, Paths.StateBak, true);
            }
        }
        catch (Exception ex) { Log.Write("state save: " + ex.Message); }
    }
}

/// <summary>
/// Идентификатор этого ПК для сервера (x-hwid, привязка ключа ACTIVATION_V2, лимит устройств).
/// 1.6.0: «сильный» id = SHA-256(MachineGuid + UUID платы (Win32_ComputerSystemProduct) + ProcessorId (Win32_Processor)).
/// WMI может быть закрыт правами/службой или зависнуть — тогда без паники: id считается по одному MachineGuid (как раньше),
/// приложение при старте никогда не падает.
/// Чтобы id не «прыгал» (WMI то отвечает, то нет) и не ломал уже привязанные ключи, он закрепляется в состоянии
/// (AppState.DeviceId): уже зарегистрированная установка остаётся на прежнем id, новая получает сильный.
/// </summary>
internal static class Device
{
    private const string Suffix = ":com.siberiaconnect.win";
    private const int WmiTimeoutMs = 4000;

    /// <summary>Идентификатор без закрепления: сильный, при любой неудаче WMI — по MachineGuid.</summary>
    public static string Id() => Strong() ?? Legacy();

    /// <summary>Как считалось до 1.6.0: только MachineGuid (запасной вариант — имя ПК и пользователя).</summary>
    public static string Legacy()
    {
        var raw = MachineGuid();
        if (string.IsNullOrEmpty(raw)) raw = Environment.MachineName + "|" + Environment.UserName;
        return Hash("sc:" + raw);
    }

    /// <summary>Id для этой установки: закреплённый в состоянии; иначе — прежний (если установка уже зарегистрирована на сервере) или сильный.</summary>
    public static string Resolve(AppState st)
    {
        try
        {
            var saved = st.DeviceId ?? "";
            if (saved.Length is >= 8 and <= 80 && saved.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return saved;
            var registered = !string.IsNullOrEmpty(st.AuthToken) || !string.IsNullOrEmpty(st.InstallSecret)
                             || !string.IsNullOrEmpty(st.SubUrl) || st.Servers.Count > 0;
            var id = registered ? Legacy() : Id();
            st.DeviceId = id;
            st.Save();
            Log.Write($"device: id закреплён ({(registered ? "прежний, установка уже зарегистрирована" : "новый")})");
            return id;
        }
        catch (Exception ex)
        {
            Log.Write("device: " + ex.Message);
            return Legacy();
        }
    }

    private static string Hash(string raw)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(raw + Suffix));
        return "win-" + Convert.ToHexString(h, 0, 12).ToLowerInvariant();
    }

    private static string MachineGuid()
    {
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return k?.GetValue("MachineGuid") as string ?? "";
        }
        catch { return ""; }
    }

    /// <summary>MachineGuid + UUID платы + ProcessorId. null — WMI недоступен или не дал ни одного значения (тогда вызывающий берёт Legacy).</summary>
    private static string Strong()
    {
        try
        {
            var guid = MachineGuid();
            if (string.IsNullOrEmpty(guid)) return null;
            string uuid = null, cpu = null;
            // WMI иногда зависает (сломанная служба, антивирус) — ждём не дольше WmiTimeoutMs, поток не блокирует запуск
            var t = Task.Run(() =>
            {
                uuid = Clean(Wmi("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID"));
                cpu = Clean(Wmi("SELECT ProcessorId FROM Win32_Processor", "ProcessorId"));
            });
            if (!t.Wait(WmiTimeoutMs)) { Log.Write("device: WMI не ответил — id по MachineGuid"); return null; }
            if (string.IsNullOrEmpty(uuid) && string.IsNullOrEmpty(cpu)) { Log.Write("device: WMI пуст — id по MachineGuid"); return null; }
            return Hash("sc2:" + guid + "|" + (uuid ?? "") + "|" + (cpu ?? ""));
        }
        catch (Exception ex)
        {
            Log.Write("device: WMI недоступен (" + ex.GetType().Name + ") — id по MachineGuid");
            return null;
        }
    }

    private static string Wmi(string query, string prop)
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher(query);
            foreach (System.Management.ManagementBaseObject o in s.Get())
            {
                using (o)
                {
                    var v = o[prop]?.ToString();
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Заглушки производителей («все нули/F», известные фиктивные UUID) идентификатором не считаем.</summary>
    private static string Clean(string v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        v = v.Trim().ToUpperInvariant();
        var digits = v.Replace("-", "");
        if (digits.Length == 0 || digits.All(c => c == '0') || digits.All(c => c == 'F')) return null;
        if (v is "03000200-0400-0500-0006-000700080009" or "TO BE FILLED BY O.E.M." or "NONE" or "DEFAULT STRING") return null;
        return v;
    }
}

internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "SiberiaConnect";

    /// <summary>Обычный режим — ключ Run. «Весь компьютер» — задача планировщика с наивысшими правами
    /// (иначе при входе в Windows каждый раз появлялось бы окно UAC).</summary>
    public static void Set(bool on, bool tun = false)
    {
        if (AppInstance.Forbid("автозапуск")) return;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (on && !(tun && Elevation.IsAdmin)) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --autostart");
            else k.DeleteValue(Name, false);
        }
        catch (Exception ex) { Log.Write("autostart: " + ex.Message); }
        if (!Elevation.IsAdmin) return;
        try
        {
            var args = on && tun
                ? $"/Create /F /TN SiberiaConnect /TR \"\\\"{Environment.ProcessPath}\\\" --autostart\" /SC ONLOGON /RL HIGHEST"
                : "/Delete /F /TN SiberiaConnect";
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            p?.WaitForExit(8000);
        }
        catch (Exception ex) { Log.Write("schtasks: " + ex.Message); }
    }
}

/// <summary>Права администратора — нужны только режиму «Весь компьютер» (виртуальный адаптер).</summary>
internal static class Elevation
{
    public static readonly bool IsAdmin = Check();

    private static bool Check()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>Перезапуск с правами администратора (окно UAC). false — пользователь отказался.</summary>
    public static bool Relaunch(string extraArgs)
    {
        if (AppInstance.Forbid("перезапуск с правами администратора")) return false;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath, "--takeover " + extraArgs)
                { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Exception ex) { Log.Write("elevate: " + ex.Message); return false; }
    }
}

/// <summary>Системный прокси Windows (WinINet): включаем на время VPN и возвращаем как было.</summary>
internal static class SysProxy
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string Bypass = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;*.local;<local>";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int length);

    private static void Refresh()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // SETTINGS_CHANGED
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // REFRESH
        }
        catch { }
    }

    public static void Enable(string address, AppState st)
    {
        if (AppInstance.Forbid("включение системного прокси")) return;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key, true);
            if (!st.ProxySaved)
            {
                var cur = k.GetValue("ProxyServer") as string ?? "";
                st.PrevProxyEnable = Convert.ToInt32(k.GetValue("ProxyEnable") ?? 0);
                st.PrevProxyServer = cur == address ? "" : cur;
                st.PrevProxyOverride = k.GetValue("ProxyOverride") as string ?? "";
                st.ProxySaved = true;
            }
            st.OurProxy = address;
            st.Save();
            k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            k.SetValue("ProxyServer", address, RegistryValueKind.String);
            k.SetValue("ProxyOverride", Bypass, RegistryValueKind.String);
            Refresh();
        }
        catch (Exception ex) { Log.Write("proxy on: " + ex.Message); }
    }

    public static void Restore(AppState st)
    {
        if (AppInstance.Forbid("восстановление системного прокси")) return;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key, true);
            var cur = k.GetValue("ProxyServer") as string ?? "";
            bool ours = !string.IsNullOrEmpty(st.OurProxy) && cur == st.OurProxy;
            if (st.ProxySaved)
            {
                if (st.PrevProxyEnable == 1 && !string.IsNullOrEmpty(st.PrevProxyServer))
                {
                    k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", st.PrevProxyServer, RegistryValueKind.String);
                    k.SetValue("ProxyOverride", st.PrevProxyOverride ?? "", RegistryValueKind.String);
                }
                else
                {
                    k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                    if (ours)
                    {
                        if (string.IsNullOrEmpty(st.PrevProxyServer)) k.DeleteValue("ProxyServer", false);
                        else k.SetValue("ProxyServer", st.PrevProxyServer, RegistryValueKind.String);
                        k.SetValue("ProxyOverride", st.PrevProxyOverride ?? "", RegistryValueKind.String);
                    }
                }
            }
            else if (ours)
            {
                k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            }
            st.ProxySaved = false;
            st.Save();
            Refresh();
        }
        catch (Exception ex) { Log.Write("proxy off: " + ex.Message); }
    }
}

/// <summary>sec_v4: TLS к нашим серверам принимается, только если цепочка ведёт к корню Let's Encrypt (ISRG Root X1/X2).
/// Поддельный корневой сертификат, установленный в систему, не поможет подменить ответы.</summary>
internal static class Pinning
{
    private static readonly string[] Roots =
    {
        "96BCEC06264976F37460779ACF28C5A7CFE8A3C0AAE11A8FFCEE05C0BDDF08C6", // ISRG Root X1
        "69729B8E15A86EFC177A57AFB7171DFC64ADD28C2FCA8CF1507E34453CCB1470", // ISRG Root X2
        "0FC0901CCA2BAE9E9FDBB02D50D02F1094F7B36672086991B9E897626DC485F0", // ISRG Root YE (с 11.2026)
        "072639D0B140D5BFFAE16AD9C3F6CC6086040621F51EE61A6D46A8915C07CF76"  // ISRG Root YR
    };
    private static readonly DateTime Until = new(2030, 1, 1);

    public static bool Check(HttpRequestMessage req, X509Certificate2 cert, X509Chain chain, SslPolicyErrors errors)
    {
        if (errors != SslPolicyErrors.None) return false;
        if (DateTime.UtcNow > Until) return true;
        if (chain != null)
        {
            foreach (var el in chain.ChainElements)
            {
                var h = Convert.ToHexString(el.Certificate.GetCertHash(HashAlgorithmName.SHA256));
                if (Roots.Contains(h)) return true;
            }
        }
        Log.Write("TLS pin failed: " + req?.RequestUri?.Host);
        return false;
    }
}
