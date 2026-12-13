using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SiberiaConnect;

/// <summary>
/// VPN-движок: подписка Siberia Connect → серверы → Xray → системный прокси.
/// Замок: принимается только подписка с наших адресов, других серверов в приложении нет.
/// </summary>
public sealed partial class VpnCore
{
    public static readonly string[] AllowedHosts = { "snezhnet.duckdns.org", "sibirapp.duckdns.org", "sibir-cloud-api.ru" };   // 1.3.2: + relay (новые входы получали его и видели пустой список)
    private const int SocksPortBase = 20808;

    public AppState State { get; }
    public string DeviceId { get; }
    public bool Running { get; private set; }
    public bool Busy { get; private set; }
    public long Since { get; private set; }

    /// <summary>События для интерфейса: {type:'state', state:'connecting|on|off|error', error}</summary>
    public event Action<JsonObject> Changed;

    private readonly object _gate = new();
    private Process _proc;
    private volatile bool _stopping;
    private int _httpPort;
    private int _socksPort;
    private Process _tun;
    public bool TunActive { get; private set; }

    private static readonly HttpClient Direct = new(new HttpClientHandler
    {
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        ServerCertificateCustomValidationCallback = Pinning.Check
    }) { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly HttpClient ViaSystem = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ServerCertificateCustomValidationCallback = Pinning.Check
    }) { Timeout = TimeSpan.FromSeconds(20) };

    public VpnCore()
    {
        State = AppState.Load();
        DeviceId = Device.Resolve(State);   // 1.6.0: закреплён в состоянии; WMI недоступен — запасной MachineGuid, падения нет
        KillOrphans();
        if (State.ProxySaved) SysProxy.Restore(State); // после сбоя/выключения ПК — вернуть интернет
        Session.End();                                 // 1.1.0: метка от прошлого запуска больше не нужна
        Recovery.Sweep();                              // 1.1.0: забытый адаптер «Весь компьютер»
    }

    public bool HasSub => State.Servers.Count > 0;

    // Быстрый TCP-замер для интерфейса. Рейтинг «Авто» продолжает использовать отдельную проверку туннеля.
    private readonly object _latencyGate = new();
    private readonly Dictionary<string, int> _nodeLatency = new();
    private long _latencyStarted = -20000;
    private int _latencyGeneration;
    private bool _latencyBusy;

    public int NodeLatencyOf(string guid)
    {
        lock (_latencyGate)
            return _nodeLatency.TryGetValue(guid, out var delay) ? delay : 0;
    }

    public void InvalidateNodeLatency()
    {
        lock (_latencyGate)
        {
            _latencyGeneration++;
            _nodeLatency.Clear();
            _latencyStarted = Environment.TickCount64 - 20000;
        }
    }

    public async Task<bool> RefreshNodeLatency()
    {
        int generation;
        lock (_latencyGate)
        {
            var now = Environment.TickCount64;
            if (_latencyBusy || now - _latencyStarted < 20000) return false;
            _latencyBusy = true;
            _latencyStarted = now;
            generation = _latencyGeneration;
        }

        try
        {
            ServerItem[] servers;
            lock (_gate) servers = State.Servers.ToArray();
            var delays = new int[servers.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, servers.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4 },
                async (index, _) => { delays[index] = await MeasureNodeLatency(servers[index]); });

            lock (_latencyGate)
            {
                if (generation != _latencyGeneration) return false;
                _nodeLatency.Clear();
                for (var i = 0; i < servers.Length; i++) _nodeLatency[servers[i].Guid] = delays[i];
                return true;
            }
        }
        finally
        {
            lock (_latencyGate) _latencyBusy = false;
        }
    }

    private static async Task<int> MeasureNodeLatency(ServerItem server)
    {
        if (!Uri.TryCreate(server.Uri, UriKind.Absolute, out var address) ||
            !address.Scheme.Equals("vless", StringComparison.OrdinalIgnoreCase) ||
            address.IsLoopback || string.IsNullOrEmpty(address.IdnHost) ||
            address.Port is < 1 or > 65535)
            return 0;

        using var socket = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
        var watch = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(address.IdnHost, address.Port, timeout.Token);
            return Math.Max(1, (int)watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) { return -1; }
        catch (SocketException) { return -1; }
        catch (ArgumentException) { return -1; }
    }


    /// <summary>1.3.2: та же подписка на запасном адресе (snezhnet:2096 ↔ relay sibir-cloud-api.ru:9443) — путь и ключ те же.</summary>
    internal static IEnumerable<string> SubCandidates(string url)
    {
        yield return url;
        Uri u;
        try { u = new Uri(url); } catch { yield break; }
        var h = u.IdnHost.ToLowerInvariant();
        string alt = h == "sibir-cloud-api.ru" ? "snezhnet.duckdns.org:2096"
                   : h == "snezhnet.duckdns.org" ? "sibir-cloud-api.ru:9443" : null;
        if (alt != null) yield return $"https://{alt}{u.PathAndQuery}";
    }

    public static bool IsAllowedSubUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        return u.Scheme == Uri.UriSchemeHttps
               && string.IsNullOrEmpty(u.UserInfo)
               && AllowedHosts.Contains(u.IdnHost.ToLowerInvariant());
    }

    // ───────────────────────── Подписка ─────────────────────────

    // Изменился состав, а не только количество: замена узла и его переименование тоже важны для WebView.
    internal event Action ProfileChanged;
    private int _profileRequest;

    // Вызывается под _gate при явном отказе или смене владельца. Старый запрос уже не вернёт этот профиль.
    private void ClearSubscription()
    {
        ++_profileRequest;
        Interlocked.Increment(ref _userGen);
        if (Running) Disconnect();
        State.SubUrl = "";
        State.Servers = new List<ServerItem>();
        State.Selected = "";
        State.LastUpdate = DateTime.MinValue;
        ActiveGuid = "";
        InvalidateNodeLatency();
    }

    public JsonObject UpdateSub(string url) => UpdateSub(url, Fetch);

    internal JsonObject UpdateSub(string url, Func<HttpClient, string, string> fetch, bool fromStatus = false,
        string expectedToken = null)
    {
        var o = new JsonObject { ["type"] = "sub" };
        if (!IsAllowedSubUrl(url))
        {
            o["ok"] = false; o["error"] = "Это не ключ Siberia Connect";
            return o;
        }
        url = url.Trim();
        int request;
        string token;
        lock (_gate)
        {
            token = State.AuthToken;
            if (expectedToken != null && expectedToken != token) return Fail("Профиль уже изменился");
            request = ++_profileRequest;
        }
        bool Stale() => request != _profileRequest || token != State.AuthToken;
        JsonObject Fail(string message)
        {
            o["ok"] = false;
            o["error"] = message;
            return o;
        }
        try
        {
            List<string> links = new();
            foreach (var cand in SubCandidates(url))
            {
                string body;
                try { body = fetch(Direct, cand); }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    return Fail("Список серверов временно недоступен. Попробуй позже");
                }
                catch (Exception e1)
                {
                    Log.Write($"sub direct ({new Uri(cand).Host}): " + e1.Message);
                    try { body = fetch(ViaSystem, cand); }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        return Fail("Список серверов временно недоступен. Попробуй позже");
                    }
                    catch (Exception e2) { Log.Write($"sub system ({new Uri(cand).Host}): " + e2.Message); continue; }
                }
                links = ParseSub(body, out bool denied);
                if (denied)
                {
                    // HTTP 200 с заглушкой — отказ, а не сбой транспорта. Не обращаться ко второму зеркалу.
                    lock (_gate)
                    {
                        if (Stale()) return Fail("Профиль уже изменился");
                        if (fromStatus || url == State.SubUrl)
                        {
                            ClearSubscription();
                            State.Save();
                            ProfileChanged?.Invoke();
                        }
                    }
                    return Fail("Ключ не принят. Проверь подписку и лимит устройств");
                }
                if (links.Count > 0) break;
                Log.Write($"sub ({new Uri(cand).Host}): пустой или неполный ответ, пробую запасной адрес");
            }
            if (links.Count == 0)
            {
                o["ok"] = false; o["error"] = "Сервер не выдал список. Проверь интернет или лимит устройств";
                return o;
            }
            var list = links
                .Select(l => new ServerItem { Guid = Hash(l), Name = NameOf(l), Uri = l })
                .GroupBy(s => s.Guid).Select(g => g.First()).ToList();
            int? restart = null;
            lock (_gate)
            {
                if (Stale()) return Fail("Профиль уже изменился");
                var prev = State.Servers.FirstOrDefault(s => s.Guid == State.Selected);
                State.SubUrl = url;
                State.Servers = list;
                if (!list.Any(s => s.Guid == State.Selected))
                    State.Selected = (list.FirstOrDefault(s => prev != null && s.Name == prev.Name) ?? list[0]).Guid;
                State.LastUpdate = DateTime.UtcNow;
                State.Save();
                if (Running && (State.AutoSelect
                    ? !list.Any(s => s.Guid == ActiveGuid)
                    : prev != null && prev.Guid != State.Selected))
                    restart = Volatile.Read(ref _userGen);
            }
            InvalidateNodeLatency();
            Log.Write($"sub ok: {list.Count} servers");
            ProfileChanged?.Invoke();
            if (restart is int gen) Task.Run(() => Reconnect(gen));
            o["ok"] = true; o["count"] = list.Count; o["updated"] = 1; o["error"] = "";
        }
        catch (Exception ex)
        {
            Log.Write("sub error: " + ex.Message);
            o["ok"] = false; o["error"] = "Не удалось обновить ключ — нет связи с сервером";
        }
        return o;
    }

    /// <summary>Тихое обновление списка серверов раз в несколько часов.</summary>
    public void RefreshIfDue()
    {
        if (Busy) return;
        if (!string.IsNullOrEmpty(State.AuthToken)) { try { CheckStatus(); } catch (Exception ex) { Log.Write("auth: " + ex.Message); } }
        if (Lock != null || !HasSub || string.IsNullOrEmpty(State.SubUrl)) return;
        if (DateTime.UtcNow - State.LastUpdate < TimeSpan.FromHours(3)) return;
        UpdateSub(State.SubUrl);
    }

    private string Fetch(HttpClient http, string url)
    {
        if (AppInstance.DenyRemote("подписка", new Uri(url).Host))
            throw new InvalidOperationException("Режим экземпляра: запросы к серверу запрещены");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", $"v2rayN/7.0 SiberiaConnect/{AppInfo.Version} (Windows)");
        req.Headers.TryAddWithoutValidation("x-hwid", DeviceId);
        req.Headers.TryAddWithoutValidation("x-device-os", "Windows");
        req.Headers.TryAddWithoutValidation("x-ver-os", Environment.OSVersion.Version.ToString());
        req.Headers.TryAddWithoutValidation("x-device-model", "PC");
        using var resp = http.Send(req);
        resp.EnsureSuccessStatusCode();
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("Неполный ответ подписки", null, resp.StatusCode);
        using var s = resp.Content.ReadAsStream();
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    internal static List<string> ParseSub(string body) => ParseSub(body, out _);

    private static List<string> ParseSub(string body, out bool denied)
    {
        denied = false;
        var text = (body ?? "").Trim();
        if (!text.Contains("://"))
        {
            var dec = TryB64(text);
            if (dec != null) text = dec;
        }
        var links = new List<string>();
        var invalid = false;
        foreach (var line in text.Split('\n'))
        {
            var link = line.Trim().TrimStart('\uFEFF');
            if (link.Length == 0 || link.StartsWith('#')) continue;
            // Заглушка встречается и в base64: определяем по метке, а не по числу узлов.
            const string refused = "Ключ не принят";
            var label = NameOf(link).Replace('+', ' ').Replace("🔒", "").Trim();
            if (label.Equals(refused, StringComparison.OrdinalIgnoreCase) ||
                label.StartsWith(refused + " —", StringComparison.OrdinalIgnoreCase) ||
                link.StartsWith("🔒 " + refused, StringComparison.OrdinalIgnoreCase))
            {
                denied = true;
                return new();
            }
            if (!link.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(link, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host))
            {
                invalid = true;
                continue;
            }
            if (u.IsLoopback || string.IsNullOrWhiteSpace(u.UserInfo) || u.Port is < 1 or > 65535 ||
                (u.AbsolutePath != "/" && u.AbsolutePath != "")) invalid = true;
            else links.Add(link);
        }
        // Любая оборванная строка делает весь профиль непригодным: не заменять рабочий список его частью.
        return invalid ? new() : links;
    }

    private static string TryB64(string s)
    {
        try
        {
            var t = new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray()).Replace('-', '+').Replace('_', '/');
            t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(t));
        }
        catch { return null; }
    }

    /// <summary>Идентичность сервера — его ссылка без имени (#…): переименование в подписке не должно считаться «сервер пропал» и рвать подключение при обновлении списка.</summary>
    private static string Hash(string s)
    {
        var i = s.IndexOf('#');
        var key = i >= 0 ? s[..i] : s;
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)), 0, 8).ToLowerInvariant();
    }

    private static string NameOf(string link)
    {
        var i = link.IndexOf('#');
        if (i < 0 || i == link.Length - 1) return "Siberia Connect";
        try { return Uri.UnescapeDataString(link[(i + 1)..]).Trim(); }
        catch { return link[(i + 1)..]; }
    }

    // ───────────────────────── Подключение ─────────────────────────

    // Учитываем запрошенный режим и права до запуска движка. Фоновая работа
    // не должна молча заменять «Весь компьютер» прокси для отдельных программ.
    internal enum ConnectionPath { Proxy, Tunnel, NeedsElevation, InstanceDenied }
    internal static ConnectionPath PathFor(bool tun, bool admin, bool isolated) =>
        !tun ? ConnectionPath.Proxy : isolated ? ConnectionPath.InstanceDenied :
        admin ? ConnectionPath.Tunnel : ConnectionPath.NeedsElevation;

    internal ConnectionPath RequestedPath => PathFor(State.TunMode, Elevation.IsAdmin, AppInstance.Active);

    public void Connect() => Connect(-1);

    public void Connect(int gen)
    {
        lock (_gate)
        {
            if (gen >= 0 && gen != Volatile.Read(ref _userGen)) { Log.Write("connect: пользователь отключил VPN — восстановление отменено"); return; }
            if (Running) { Fire("on"); return; }
            var path = RequestedPath;
            if (path == ConnectionPath.InstanceDenied)
            {
                FireError("Режим экземпляра: «Весь компьютер» запрещён. Выключи его в настройках"); return;
            }
            if (path == ConnectionPath.NeedsElevation)
            {
                FireError("Для режима «Весь компьютер» нужно разрешение Windows. Открой приложение и нажми «Подключить»"); return;
            }
            var srv = State.Servers.FirstOrDefault(s => s.Guid == State.Selected) ?? State.Servers.FirstOrDefault();
            var gated = false;
            if (srv == null && !string.IsNullOrEmpty(State.AuthToken))
            {
                // 1.3.0: ключа ещё нет, но есть вход — спрашиваем сервер (выдаст ключ или скажет, почему нельзя)
                gated = true;
                var g0 = AccountGate();
                if (g0 != null) { FireError(g0); return; }
                srv = State.Servers.FirstOrDefault();
            }
            if (srv == null) { FireError("Сначала обнови ключ"); return; }
            Busy = true;
            Fire("connecting");
            try
            {
                var gate = gated ? null : AccountGate();   // 1.3.0: подписка кончилась / нет мест — говорим сразу, без «вечного подключения»
                if (gate != null) { FireError(gate); return; }
                srv = State.Servers.FirstOrDefault(s => s.Guid == State.Selected) ?? State.Servers.FirstOrDefault();
                if (srv == null) { FireError("Список серверов недоступен. Обнови ключ"); return; }
                var auto = State.AutoSelect && State.Servers.Count > 1;
                // 1.2.0: «Северное Сияние» — реальная проверка всех серверов (1.4.0: только узлы с ответом 204)
                // 1.5.0: рейтинг целиком; узел, обрывающий поток на объёме, «замораживается» — берём следующий (до 3 попыток)
                // 1.10.0: знакомая сеть — сразу пробуем узел, через который здесь уже прошёл трафик, без опроса всех узлов.
                // Не заработал за ограниченное время — обычный выбор (уже опробованный узел второй раз не берём).
                var netKey = auto ? NetKey.Current() : null;
                var saved = NodeMemory.Recall(State, netKey, State.Servers.Where(s => !IsBridge(s)));
                if (netKey != null && saved == null && NodeMemory.RecallGuid(State, netKey) != null) NodeMemory.Forget(State, netKey);   // узла уже нет в подписке
                string err = null;
                ServerItem chosen = null;
                var tried = new HashSet<string>();

                // один узел: запуск ядра → ответ 204 → реальный объём через туннель (одного статуса «запущено» мало)
                string TryNode(ServerItem c, bool quick)
                {
                    var e = StartCore(c, true);
                    if (e != null)
                    {
                        Log.Write("start with geo failed: " + e + " — retry without geo");
                        e = StartCore(c, false);
                    }
                    if (e != null) return e;
                    if (!VerifyCore(quick))
                    {
                        // 1.4.0: проверяем реальный трафик, чтобы не показывать «Подключено» впустую
                        Log.Write($"connect: {c.Name} не отдал 204");
                        StopProc();
                        return "no204";
                    }
                    if (auto && !Bulk(_httpPort).GetAwaiter().GetResult())
                    {
                        Log.Write($"connect: {c.Name} — 204 есть, объём обрывается (заморозка) — следующий узел");
                        Freeze(c.Guid);
                        StopProc();
                        return "freeze";
                    }
                    return null;
                }

                if (saved != null && !IsFrozen(saved.Guid))
                {
                    Log.Write($"auto: знакомая сеть — сразу пробую {saved.Name}");
                    tried.Add(saved.Guid);
                    err = TryNode(saved, quick: true);
                    if (err == null) chosen = saved;
                    else
                    {
                        NodeMemory.Forget(State, netKey);
                        Log.Write("auto: запомненный узел не заработал — обычный выбор без него");
                    }
                }
                if (chosen == null)
                {
                    // 1.2.0: «Северное Сияние» — реальная проверка всех серверов (1.4.0: только узлы с ответом 204)
                    // 1.5.0: рейтинг целиком; узел, обрывающий поток на объёме, «замораживается» — берём следующий (до 3 попыток)
                    var cands = (auto ? RankAuto() : new List<ServerItem> { srv }).Where(c => !tried.Contains(c.Guid)).ToList();
                    if (cands.Count == 0)
                    {
                        Log.Write("auto: ни один узел не отдал 204 — не подключаемся");
                        ReportIncident(TelemetryGate.TunnelTimeout, 0);   // 1.7.0: фон; сам отфильтрует «нет интернета»
                        FireError(AutoBridgeOnly
                            ? "Основные серверы сейчас недоступны. Если нужен обход блокировок — выбери сервер «Тайга» вручную (кнопка «Сменить»)"
                            : "Не удалось подключиться. Попробуйте сменить локацию");
                        return;
                    }
                    foreach (var c in cands.Take(auto ? 3 : 1))
                    {
                        err = TryNode(c, quick: false);
                        if (err != null) continue;
                        chosen = c;
                        break;
                    }
                }
                // в историю сети — только если трафик реально прошёл и сеть за время подключения не сменилась
                if (chosen != null && auto && netKey != null && NetKey.Current() == netKey) NodeMemory.Remember(State, netKey, chosen.Guid, chosen.Name);
                if (chosen == null)
                {
                    // 1.7.0: в телеметрию — только сбои сети/протокола; локальные ошибки запуска движка (порт занят и т.п.) не шлём
                    if (err == "no204") ReportIncident(TelemetryGate.TunnelTimeout, 0);
                    else if (err == "freeze") ReportIncident(TelemetryGate.NoTraffic, 0);
                    FireError(err switch
                    {
                        "no204" => auto ? "Не удалось подключиться. Попробуйте ещё раз чуть позже"
                                        : "Не удалось подключиться. Попробуйте сменить локацию",
                        "freeze" => "Не удалось подключиться. Попробуйте сменить локацию",
                        null => "Не удалось подключиться",
                        _ => err
                    });
                    return;
                }
                srv = chosen;
                if (path != RequestedPath)
                {
                    StopProc();
                    FireError("Режим изменился во время подключения. Подключись ещё раз");
                    return;
                }
                if (path == ConnectionPath.Tunnel)
                {
                    var tunIps = TunConfigBuilder.ServerIps(srv.Uri);
                    var terr = StartTun(tunIps);
                    if (terr != null && terr.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1.3.1: адрес держит старый адаптер — убираем его и пробуем ещё раз
                        Log.Write("tun: адрес занят старым адаптером — уборка и повтор");
                        Recovery.Sweep();
                        Thread.Sleep(800);
                        terr = StartTun(tunIps);
                        if (terr != null && terr.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                            terr = "Режим «Весь компьютер» не запустился: его адрес занят другим VPN-приложением. " +
                                   "Закрой другие VPN (например, Happ) и попробуй снова";
                    }
                    if (terr != null) { StopProc(); FireError(terr); return; }
                }
                else if (!AppInstance.Active && !SysProxy.TryEnable($"127.0.0.1:{_httpPort}", State))
                {
                    StopProc();
                    SysProxy.Restore(State);
                    FireError("Не удалось включить системный прокси Windows. VPN не подключён");
                    return;
                }
                Running = true;
                ActiveGuid = srv.Guid;
                Since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Session.Begin(TunActive);   // 1.1.0: при аварийном выходе сторож вернёт интернет
                Guard.Ensure();
                StartHealth();              // 1.2.0
                Fire("on");
                Log.Write($"connected: {srv.Name}" + (auto ? " (авто)" : ""));
            }
            catch (Exception ex)
            {
                Log.Write("connect: " + ex);
                StopProc();
                FireError("Не удалось подключиться: " + ex.Message);
            }
            finally { Busy = false; }
        }
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            StopHealth();
            StopTun();
            StopProc();
            SysProxy.Restore(State);
            Session.End();
            Running = false;
            Since = 0;
            Fire("off");
        }
    }

    /// <summary>1.10.0: растёт при каждом «Отключить» от пользователя — восстановление связи, начатое раньше, не должно включить VPN обратно.</summary>
    private int _userGen;

    // Снимок делаем до постановки в очередь, а не при старте отложенной работы.
    internal void QueueReconnect()
    {
        int gen = Volatile.Read(ref _userGen);
        Task.Run(() => Reconnect(gen));
    }

    private void Reconnect(int gen)
    {
        lock (_gate)
        {
            if (!Running || gen != Volatile.Read(ref _userGen)) return;
            Disconnect();
        }
        Connect(gen);
    }

    public void Select(string guid)
    {
        bool reconnect;
        int gen = Volatile.Read(ref _userGen);
        lock (_gate)
        {
            if (guid == AutoGuid)
            {
                if (State.AutoSelect) return;
                State.AutoSelect = true;
                reconnect = Running;
            }
            else
            {
                if (!State.Servers.Any(s => s.Guid == guid)) return;
                State.AutoSelect = false;
                State.Selected = guid;
                reconnect = Running && ActiveGuid != guid;   // уже на нём — переподключаться незачем
                // Проверка соединения и статуса подписки нужна и в ручном режиме.
            }
            State.Save();
        }
        if (reconnect) Reconnect(gen);
    }

    /// <summary>Выход из приложения / выключение ПК.</summary>
    public void Shutdown()
    {
        Interlocked.Increment(ref _userGen);
        try
        {
            _stopping = true;
            StopHealth();
            try { if (_tun != null && !_tun.HasExited) _tun.Kill(true); } catch { }
            try { if (_proc != null && !_proc.HasExited) _proc.Kill(true); } catch { }
            SysProxy.Restore(State);
            Session.End();
            Running = false;
        }
        catch { }
    }

    /// <summary>1.1.0: восстановление из зашифрованной копии. Потом список серверов обновляется с сервера.</summary>
    internal JsonObject RestoreBackup(Backup.Data d)
    {
        var was = Running;
        if (was) Disconnect();
        lock (_gate)
        {
            ++_profileRequest;
            State.SubUrl = d.SubUrl;
            State.Servers = d.Servers;
            State.Selected = d.Servers.Any(s => s.Guid == d.Selected) ? d.Selected : d.Servers.FirstOrDefault()?.Guid ?? "";
            State.AutoStart = d.AutoStart;
            State.TunMode = d.TunMode;
            State.Backdrop = WindowFx.Normalize(d.Backdrop);
            State.AutoSelect = d.AutoSelect;
            if (!string.IsNullOrEmpty(d.InstallSecret)) { State.InstallSecret = d.InstallSecret; State.AuthToken = ""; State.AutoRegDone = true; }
            State.LastUpdate = DateTime.MinValue;
            State.Save();
        }
        Log.Write($"backup: восстановлено ({d.Servers.Count} серверов в копии)");
        if (!string.IsNullOrEmpty(State.InstallSecret) && string.IsNullOrEmpty(State.AuthToken)) AutoRegister();
        var r = UpdateSub(State.SubUrl);   // нет связи — останутся серверы из копии
        if (was && HasSub) Connect();
        return r;
    }

    private string StartCore(ServerItem srv, bool useGeo)
    {
        if (!File.Exists(Paths.Xray)) return "Не найден движок VPN. Переустанови Siberia Connect";
        StopProc();
        int socks = FreePort(SocksPortBase);
        _socksPort = socks;
        _httpPort = FreePort(socks + 1);
        string cfg;
        try { cfg = XrayConfig.Build(srv.Uri, socks, _httpPort, useGeo, State.TunMode && Elevation.IsAdmin); }
        catch (Exception ex) { return "Неверные данные сервера: " + ex.Message; }
        File.WriteAllText(Paths.CoreConfig, cfg, new UTF8Encoding(false));

        var psi = new ProcessStartInfo(Paths.Xray, $"run -c \"{Paths.CoreConfig}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Paths.CoreDir
        };
        psi.Environment["XRAY_LOCATION_ASSET"] = Paths.CoreDir;
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var tail = new StringBuilder();
        DataReceivedEventHandler h = (_, e) =>
        {
            if (e.Data == null) return;
            Log.Core(e.Data);
            lock (tail)
            {
                tail.AppendLine(e.Data);
                if (tail.Length > 4000) tail.Remove(0, tail.Length - 4000);
            }
        };
        p.OutputDataReceived += h;
        p.ErrorDataReceived += h;
        _stopping = false;
        p.Start();
        CoreJob.Add(p);   // 1.1.0: ядро не переживёт приложение
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 8000)
        {
            if (p.HasExited)
            {
                DeleteConfig();
                string last;
                lock (tail) last = tail.ToString().Trim().Split('\n').LastOrDefault() ?? "";
                return "Движок VPN остановился: " + last.Trim();
            }
            if (PortOpen(_httpPort))
            {
                DeleteConfig();   // sec_v4: ядро уже прочитало конфиг — не держим ключ на диске
                _proc = p;
                p.Exited += OnCoreExited;
                if (p.HasExited) return "Движок VPN остановился сразу после запуска";
                return null;
            }
            Thread.Sleep(150);
        }
        try { p.Kill(true); } catch { }
        DeleteConfig();
        return "Движок VPN долго запускается — попробуй ещё раз";
    }

    private static void DeleteConfig()
    {
        try { if (File.Exists(Paths.CoreConfig)) File.Delete(Paths.CoreConfig); } catch { }
    }

    private void OnCoreExited(object sender, EventArgs e)
    {
        if (_stopping) return;
        int gen = Volatile.Read(ref _userGen);
        Log.Write("core exited unexpectedly");
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _proc) && !ReferenceEquals(sender, _tun)) return;
            StopHealth();
            StopTun();
            StopProc();
            SysProxy.Restore(State);
            Session.End();
            Running = false;
            Since = 0;
        }
        ReportIncident(TelemetryGate.SessionDropped, 6000);   // 1.7.0: через 6 с — когда сеть уже без мёртвого туннеля
        if (TryFailover(gen)) return;   // 1.2.0: в «Авто» сами подключаемся к другому серверу
        FireError("Соединение прервалось. Нажмите на снежинку, чтобы подключиться снова");
    }

    private void StopProc()
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;
        _stopping = true;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(true);
                p.WaitForExit(3000);
            }
        }
        catch { }
        finally { try { p.Dispose(); } catch { } }
    }

    public static void KillOrphans()
    {
        // движки ищутся по пути core\ установки: экземпляр, запущенный из той же папки, что и стабильная версия, убил бы её ядра
        if (AppInstance.Forbid("уничтожение «осиротевших» ядер")) return;
        foreach (var path in new[] { Paths.Xray, Paths.SingBox })
            foreach (var p in OurProcesses(path))
                try { using (p) p.Kill(true); } catch { }
    }

    /// <summary>1.1.0: запущен ли наш xray/sing-box (из папки приложения, а не чужой).</summary>
    public static bool OurCoreRunning(string path)
    {
        var any = false;
        foreach (var p in OurProcesses(path)) { any = true; p.Dispose(); }
        return any;
    }

    private static List<Process> OurProcesses(string path)
    {
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                var f = p.MainModule?.FileName;
                if (f != null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(p);
                    continue;
                }
            }
            catch { }
            p.Dispose();
        }
        return list;
    }

    // ───────────────────────── «Весь компьютер» (TUN) ─────────────────────────
    // sing-box поднимает виртуальный адаптер (wintun) и отдаёт весь трафик в локальный SOCKS Xray.
    // Трафик самого Xray и локальная сеть (принтеры, роутер) идут мимо адаптера.

    private string StartTun(string[] serverIps)
    {
        if (AppInstance.Forbid("режим «Весь компьютер» (TUN)")) return "Режим экземпляра: «Весь компьютер» запрещён";
        if (!File.Exists(Paths.SingBox)) return "Не найден компонент «Весь компьютер». Переустанови Siberia Connect";
        StopTun();
        Recovery.Sweep();   // 1.1.0: адаптер, оставшийся после сбоя, мешал бы новому
        TunOwner.Write();   // 1.6.0: метка «адаптер этой установки» — по ней Recovery после сбоя уберёт именно его
        Log.Write("tun: мимо адаптера " + (serverIps.Length > 0 ? string.Join(", ", serverIps) : "— (адрес сервера не определён)"));
        try { File.WriteAllText(Paths.TunConfig, TunConfigBuilder.Build(_socksPort, serverIps), new UTF8Encoding(false)); }
        catch (Exception ex) { return "Не удалось подготовить режим «Весь компьютер»: " + ex.Message; }
        var psi = new ProcessStartInfo(Paths.SingBox, $"run -c \"{Paths.TunConfig}\" -D \"{Paths.Data}\" --disable-color")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Paths.CoreDir
        };
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var tail = new StringBuilder();
        DataReceivedEventHandler h = (_, e) =>
        {
            if (e.Data == null) return;
            Log.Core("[tun] " + e.Data);
            lock (tail) { tail.AppendLine(e.Data); if (tail.Length > 3000) tail.Remove(0, tail.Length - 3000); }
        };
        p.OutputDataReceived += h;
        p.ErrorDataReceived += h;
        _stopping = false;
        p.Start();
        CoreJob.Add(p);   // 1.1.0: упало приложение → sing-box завершится, Windows уберёт адаптер и маршруты
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 10000)
        {
            if (p.HasExited)
            {
                string last;
                lock (tail) last = tail.ToString().Trim().Split('\n').LastOrDefault() ?? "";
                try { File.Delete(Paths.TunConfig); } catch { }
                return "Режим «Весь компьютер» не запустился: " + last.Trim();
            }
            if (TunUp())
            {
                Thread.Sleep(300);
                if (p.HasExited) continue;
                _tun = p;
                p.Exited += OnCoreExited;
                TunActive = true;
                try { File.Delete(Paths.TunConfig); } catch { }
                return null;
            }
            Thread.Sleep(200);
        }
        try { p.Kill(true); } catch { }
        try { File.Delete(Paths.TunConfig); } catch { }
        return "Режим «Весь компьютер» долго запускается — попробуй ещё раз";
    }

    private static bool TunUp()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                n.Name.StartsWith(TunConfigBuilder.InterfaceName, StringComparison.OrdinalIgnoreCase) &&
                n.OperationalStatus == OperationalStatus.Up);
        }
        catch { return false; }
    }

    private void StopTun()
    {
        var p = _tun;
        _tun = null;
        TunActive = false;
        if (p == null) return;
        _stopping = true;
        try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(4000); } } catch { }
        finally
        {
            try { p.Dispose(); } catch { }
            TunOwner.Clear();   // штатная остановка: адаптер исчез вместе с sing-box, метка не нужна
        }
    }

    private static int FreePort(int start)
    {
        for (int port = start; port < start + 200; port++)
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                l.Stop();
                return port;
            }
            catch { }
        }
        return start;
    }

    private static bool PortOpen(int port)
    {
        try
        {
            using var c = new TcpClient();
            var t = c.ConnectAsync(IPAddress.Loopback, port);
            return t.Wait(300) && c.Connected;
        }
        catch { return false; }
    }

    // ───────────────────────── Статистика ─────────────────────────

    public static (long rx, long tx) Traffic()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (ni.Name.Equals(TunConfigBuilder.InterfaceName, StringComparison.OrdinalIgnoreCase)) continue;
                var s = ni.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
        }
        catch { }
        return (rx, tx);
    }

    private void Fire(string state) => Changed?.Invoke(new JsonObject { ["type"] = "state", ["state"] = state });

    private void FireError(string err) =>
        Changed?.Invoke(new JsonObject { ["type"] = "state", ["state"] = "error", ["error"] = err });
}
