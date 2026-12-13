using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SiberiaConnect;

/// <summary>1.3.0: запросы к центру авторизации (/app/api/v1/…). Только наш сервер, TLS с закреплением корня.</summary>
internal static class Api
{
    private static readonly string Base = TestBase() ?? $"https://{MainForm.Host}/app/api/v1/";

    /// <summary>
    /// Шов для автотестов: SC_API_BASE подменяет адрес API, но ТОЛЬКО в режиме экземпляра и ТОЛЬКО на loopback
    /// (127.0.0.1, localhost, [::1]) с http/https и косой чертой в конце. В обычном запуске переменная игнорируется.
    /// </summary>
    private static string TestBase()
    {
        if (!AppInstance.Active) return null;
        var v = Environment.GetEnvironmentVariable("SC_API_BASE");
        if (string.IsNullOrEmpty(v)) return null;
        if (!Uri.TryCreate(v, UriKind.Absolute, out var u) || !v.EndsWith('/')
            || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)
            || !(u.IsLoopback))
        {
            Log.Write("SC_API_BASE отклонён: допустим только loopback с http/https и «/» в конце");
            return null;
        }
        return v;
    }

    private static HttpClient Make(bool proxy) => new(new HttpClientHandler
    {
        UseProxy = proxy,
        AutomaticDecompression = DecompressionMethods.All,
        ServerCertificateCustomValidationCallback = Pinning.Check
    }) { Timeout = TimeSpan.FromSeconds(6) };

    private static readonly HttpClient Direct = Make(false);
    private static readonly HttpClient ViaSystem = Make(true);

    /// <summary>(HTTP-код, ответ). Код 0 — нет связи (таймаут / сеть). Тело читается и при 4xx/5xx (409 DEVICE_LOCKED несёт поля).</summary>
    public static (int code, JsonObject body) Post(string path, JsonObject body, string token = null) =>
        Send(HttpMethod.Post, path, body, token, 0);

    /// <summary>
    /// 1.6.0: общий запрос. totalMs &gt; 0 — жёсткий общий срок на все попытки (прямой путь и системный прокси), иначе таймаут клиента (6 с на попытку).
    /// </summary>
    public static (int code, JsonObject body) Send(HttpMethod method, string path, JsonObject body, string token, int totalMs)
    {
        if (AppInstance.DenyRemote("API " + path, new Uri(Base).Host)) return (0, null);   // режим экземпляра: только SC_API_BASE (loopback)
        if (totalMs > 0) return SendBounded(method, path, body, token, totalMs);
        foreach (var http in new[] { Direct, ViaSystem })
        {
            try
            {
                using var req = BuildRequest(method, path, body, token);
                using var resp = http.Send(req);
                using var s = resp.Content.ReadAsStream();
                using var r = new StreamReader(s, Encoding.UTF8);
                return Parsed((int)resp.StatusCode, r.ReadToEnd());
            }
            catch (Exception ex) { Log.Write($"api {path}: {ex.Message}"); }
        }
        return (0, null);
    }

    /// <summary>
    /// Общий срок totalMs покрывает всё: соединение, заголовки и чтение тела, на обе попытки.
    /// Раньше срок отменял только ожидание заголовков, а чтение тела (синхронное) могло висеть дольше:
    /// сервер, приславший заголовки и замолчавший, держал вызов ~5 с. Теперь запрос идёт асинхронно с токеном отмены,
    /// а вызывающий ждёт не дольше оставшегося срока — на истечении запрос отменяется, результат (0, null).
    /// </summary>
    private static (int code, JsonObject body) SendBounded(HttpMethod method, string path, JsonObject body, string token, int totalMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(totalMs);
        foreach (var http in new[] { Direct, ViaSystem })
        {
            var left = totalMs - (int)sw.ElapsedMilliseconds;
            if (left <= 0 || cts.IsCancellationRequested) break;
            var task = SendOnce(http, method, path, body, token, cts.Token);
            try
            {
                if (!task.Wait(left))
                {
                    cts.Cancel();
                    Log.Write($"api {path}: общий срок {totalMs} мс истёк");
                    break;
                }
                if (task.Result.code >= 0) return task.Result;
            }
            catch (Exception ex) { Log.Write($"api {path}: {ex.Message}"); }
        }
        return (0, null);
    }

    /// <summary>Одна попытка. code −1 — не удалось (сообщение уже в логе), иначе HTTP-код и разобранное тело.</summary>
    private static async Task<(int code, JsonObject body)> SendOnce(HttpClient http, HttpMethod method, string path, JsonObject body, string token, CancellationToken ct)
    {
        try
        {
            using var req = BuildRequest(method, path, body, token);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var r = new StreamReader(s, Encoding.UTF8);
            var text = await r.ReadToEndAsync(ct).ConfigureAwait(false);
            return Parsed((int)resp.StatusCode, text);
        }
        catch (Exception ex) { Log.Write($"api {path}: {ex.Message}"); return (-1, null); }
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string path, JsonObject body, string token)
    {
        var req = new HttpRequestMessage(method, Base + path);
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", $"SiberiaConnectWin/{AppInfo.Version}");
        if (!string.IsNullOrEmpty(token)) req.Headers.TryAddWithoutValidation("X-App-Token", token);
        return req;
    }

    private static (int code, JsonObject body) Parsed(int code, string text)
    {
        JsonObject obj = null;
        try { obj = JsonNode.Parse(text) as JsonObject; } catch { }
        return (code, obj ?? new JsonObject());
    }

    public static string S(JsonNode n, string k)
    {
        try { return n?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; } catch { return ""; }
    }

    /// <summary>Число из JSON (целое или дробное); нет поля — 0.</summary>
    public static long L(JsonNode n, string k)
    {
        try
        {
            if (n?[k] is not JsonValue v) return 0;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<double>(out var d)) return (long)d;
        }
        catch { }
        return 0;
    }

    public static bool B(JsonNode n, string k)
    {
        try { return n?[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b; } catch { return false; }
    }
}

/// <summary>
/// 1.3.0: «ВАУ-вход». Первый запуск без ключа — аккаунт создаётся сам (секрет установки хранится только здесь,
/// зашифрован DPAPI), пробный день — сразу. Перед подключением приложение спрашивает единый статус:
/// подписка кончилась / заблокирован / нет мест — понятное сообщение вместо бесконечного «Подключаю»;
/// ключ сбросили — новый подтягивается сам.
/// </summary>
public sealed partial class VpnCore
{
    /// <summary>Последний ответ статуса (state, message, app_only, …) — для меню и интерфейса.</summary>
    public JsonObject Account { get; private set; }

    /// <summary>Токен входа поменялся (вход/выход/связка) — интерфейс кладёт его в кабинет.</summary>
    public event Action<string> TokenChanged;

    public bool NeedsAutoRegister => !HasSub && string.IsNullOrEmpty(State.AuthToken) && !State.AutoRegDone;

    // ───────────── 1.6.0: привязка ключа к устройству (ACTIVATION_V2) ─────────────
    /// <summary>
    /// Ключ привязан к другому ПК/телефону (сервер ответил 409 DEVICE_LOCKED или REBIND_AVAILABLE).
    /// Это НЕ отзыв: токен, ключ и серверы остаются, пока сервер явно не скажет 401/403.
    /// Поля: code, deviceName, canRebind, retryAfter (сек), rebindAt (unix), message.
    /// </summary>
    public JsonObject Lock { get; private set; }

    private static bool IsLockCode(string c) => c is "DEVICE_LOCKED" or "REBIND_AVAILABLE";

    /// <summary>Сессия отозвана явно: 401/403 или коды KEY_EXPIRED / DEVICE_MISMATCH. Сеть, таймаут, 5xx, 429 — НЕ отзыв.</summary>
    private static bool IsRevoked(int code, JsonObject r)
    {
        if (code is 401 or 403) return true;
        var c = Api.S(r, "code");
        return c is "KEY_EXPIRED" or "DEVICE_MISMATCH";
    }

    /// <summary>«через 2 дн. 22 ч», «через 5 ч 10 мин», «через 12 мин».</summary>
    internal static string FormatLeft(long sec)
    {
        if (sec <= 0) return "несколько минут";
        var d = sec / 86400; var h = sec % 86400 / 3600; var m = sec % 3600 / 60;
        if (d > 0) return h > 0 ? $"{d} дн. {h} ч" : $"{d} дн.";
        if (h > 0) return m > 0 ? $"{h} ч {m} мин" : $"{h} ч";
        return $"{Math.Max(1, m)} мин";
    }

    /// <summary>Разобрать ответ как блокировку привязки (поля на верхнем уровне или в status). true — это блокировка, Lock выставлен.</summary>
    private bool TryLock(int code, JsonObject r)
    {
        if (r == null || (code != 409 && code != 200)) return false;
        JsonNode src = r;
        var c = Api.S(r, "code");
        if (!IsLockCode(c) && r["status"] is JsonObject s && IsLockCode(Api.S(s, "code"))) { src = s; c = Api.S(s, "code"); }
        if (!IsLockCode(c)) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var retry = Api.L(src, "retry_after");
        var at = Api.L(src, "rebind_available_at");
        var can = c == "REBIND_AVAILABLE" || Api.B(src, "confirm_required") || (retry <= 0 && at > 0 && at <= now);
        var left = retry > 0 ? retry : Math.Max(0, at - now);
        var name = Api.S(src, "bound_device_name");
        var msg = can
            ? "Ключ привязан к другому устройству. Его можно перенести на этот ПК."
            : "Ключ привязан к другому устройству. Перенос на этот ПК станет доступен через " + FormatLeft(left);
        Lock = new JsonObject
        {
            ["code"] = c, ["deviceName"] = name, ["canRebind"] = can, ["retryAfter"] = left,
            ["rebindAt"] = at > 0 ? at : now + left, ["message"] = msg
        };
        // Единый результат для status, device и rebind: сессию сохраняем, но доступ до подтверждения не показываем.
        ++_profileRequest;
        Interlocked.Increment(ref _userGen);
        if (Running) Disconnect();
        ProfileChanged?.Invoke();
        Log.Write($"auth: {c} — ключ привязан к «{name}», перенос {(can ? "доступен" : "через " + FormatLeft(left))}; вход и ключ не трогаю");
        return true;
    }

    private JsonObject LockEvent() => new()
    {
        ["type"] = "account", ["state"] = "device_locked", ["message"] = Api.S(Lock, "message"),
        ["canRebind"] = Api.B(Lock, "canRebind"), ["retryAfter"] = Api.L(Lock, "retryAfter"),
        ["rebindAt"] = Api.L(Lock, "rebindAt"), ["deviceName"] = Api.S(Lock, "deviceName")
    };

    /// <summary>Снимок блокировки для страницы (null — нет).</summary>
    public JsonNode LockSnapshot() => Lock?.DeepClone();

    private string InstallSecret()
    {
        if (string.IsNullOrEmpty(State.InstallSecret))
        {
            State.InstallSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            State.Save();
        }
        return State.InstallSecret;
    }

    /// <summary>Вход по секрету установки: новый аккаунт (первый запуск) или тот же/связанный. true — получен токен.</summary>
    public bool AutoRegister() => AutoRegister(State.AuthToken);

    private bool AutoRegister(string initialToken)
    {
        var (code, r) = Api.Post("device", new JsonObject
        {
            ["secret"] = InstallSecret(), ["did"] = DeviceId, ["platform"] = "windows"
        });
        var token = Api.S(r, "token");
        lock (_gate)
        {
            if (initialToken != State.AuthToken || TryLock(code, r)) return false;
            if (code != 200 || r == null || !Api.B(r, "ok") || string.IsNullOrEmpty(token))
            {
                Log.Write($"auth: вход по устройству не удался ({code}) {Api.S(r, "error")}");
                if (code is 429 or 400) { State.AutoRegDone = true; State.Save(); }
                return false;
            }
            State.AuthToken = token;
            State.AutoRegDone = true;
            State.TokenFromInstall = true;
            var lc = Api.S(r, "code");
            if (!string.IsNullOrEmpty(lc) && !lc.Contains('•')) State.LoginCode = lc;
            State.Save();
            Lock = null;
        }
        Log.Write("auth: вход по устройству" + (Api.B(r, "new") ? " — создан новый аккаунт" : ""));
        TokenChanged?.Invoke(token);
        if (r["status"] is JsonObject st) ApplyStatus(st, token);
        return true;
    }

    /// <summary>1.5.0: полный выход (ручной, 401, аккаунт удалён) — для интерфейса: закрыть окна, очистить страницу.</summary>
    public event Action<string> LoggedOut;

    /// <summary>
    /// Кабинет вошёл или вышел. 1.5.0: приложение — источник истины. Отозванный токен (DeadToken) обратно не принимаем,
    /// выход кабинета = полный выход приложения.
    /// </summary>
    public void AdoptToken(string token)
    {
        token = (token ?? "").Trim();
        lock (_gate)
        {
            if (token.Length > 100 || token == (State.AuthToken ?? "")) return;
            if (token == "") { Logout("кабинет"); return; }
            if (token == State.DeadToken) { Log.Write("auth: страница вернула отозванный токен — игнорирую"); return; }
            ChangeLogin(token);
        }
        Log.Write("auth: вход из кабинета");
        Task.Run(() => { try { CheckStatus(); } catch (Exception ex) { Log.Write("auth: " + ex.Message); } });   // сразу берём ключ этого входа
    }

    // Вход по коду и вход из кабинета не могут использовать кэш предыдущей учётной записи.
    private void ChangeLogin(string token)
    {
        if (token != State.AuthToken)
        {
            ClearSubscription();
            Account = null;
            Lock = null;
            State.LoginCode = "";
        }
        State.AuthToken = token;
        State.AutoRegDone = true;
        State.TokenFromInstall = false;
        State.DeadToken = "";
        State.Save();
    }

    /// <summary>
    /// 1.5.0: атомарный выход — VPN выключается, токен, ключ, список серверов и конфиги ядра стираются одним сохранением.
    /// Секрет установки остаётся (это не вход), автосоздание гостя не повторяется.
    /// </summary>
    public void Logout(string reason)
    {
        lock (_gate)
        {
            ClearSubscription();
            if (!string.IsNullOrEmpty(State.AuthToken)) State.DeadToken = State.AuthToken;
            State.AuthToken = "";
            State.TokenFromInstall = false;
            State.AutoRegDone = true;
            State.LoginCode = "";
            State.Save();
            Account = null;
            Lock = null;
        }
        lock (_pings) { _pings.Clear(); _verified.Clear(); _foreign.Clear(); }
        lock (_frozen) _frozen.Clear();
        foreach (var f in new[] { Paths.CoreConfig, Paths.TunConfig }) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
        Log.Write("auth: выход (" + reason + ") — вход, ключ и серверы очищены");
        LoggedOut?.Invoke(reason);
    }

    /// <summary>Единый статус. null — проверить не удалось (нет связи или нет входа): подключаемся как раньше.</summary>
    public JsonObject CheckStatus()
    {
        var token = State.AuthToken;
        if (string.IsNullOrEmpty(token)) return null;
        var body = new JsonObject { ["did"] = DeviceId, ["platform"] = "windows", ["device_name"] = Environment.MachineName };
        var (code, r) = Api.Post("status", body, token);
        if (code == 0 || code == 429 || code >= 500) return null;
        lock (_gate)
        {
            if (token != State.AuthToken || TryLock(code, r)) return null;
        }
        var revoked = IsRevoked(code, r);
        var st = r?["status"] as JsonObject;
        var state = Api.S(st, "state");
        if (!revoked && (code != 200 || state is "" or "error")) return null;
        if (revoked || state == "relogin")
        {
            // Отдельный ответ /device может потребовать перенос. Не затираем его выходом по более раннему /status.
            var priorLock = Lock;
            if (State.TokenFromInstall && !string.IsNullOrEmpty(State.InstallSecret) && AutoRegister(token))
                return Account;
            lock (_gate)
            {
                if (token != State.AuthToken || (Lock != null && !ReferenceEquals(Lock, priorLock))) return null;
                if (revoked) { Logout("сессия закончилась"); return null; }
            }
        }
        ApplyStatus(st, token);
        return token == State.AuthToken ? st : null;
    }

    private static bool AccessDenied(string state) =>
        state is "expired" or "blocked" or "device_limit" or "no_account" or "none" or "relogin";

    private void ApplyStatus(JsonObject st, string token)
    {
        var state = Api.S(st, "state");
        lock (_gate)
        {
            if (token != State.AuthToken) return;
            Account = st;
            if (AccessDenied(state))
            {
                Lock = null;
                ClearSubscription();
                State.Save();
                ProfileChanged?.Invoke();
                return;
            }
            if (state != "active") return;
            if (Lock != null)
            {
                Lock = null;
                ProfileChanged?.Invoke();
            }
        }
        var link = Api.S(st, "link");
        if (!string.IsNullOrEmpty(link) && !IsAllowedSubUrl(link))
            Log.Write("auth: сервер выдал ссылку на неизвестный адрес — игнорирую: " + (Uri.TryCreate(link, UriKind.Absolute, out var bad) ? bad.Host : "?"));
        if (IsAllowedSubUrl(link) && (link != State.SubUrl || !HasSub))
        {
            Log.Write("auth: сервер выдал новый ключ устройства — обновляю");
            UpdateSub(link, Fetch, fromStatus: true, expectedToken: token);
        }
    }

    /// <summary>Перед подключением: null — можно подключаться, иначе текст, почему нельзя.</summary>
    private string AccountGate()
    {
        JsonObject st;
        var had = !string.IsNullOrEmpty(State.AuthToken);
        try { st = CheckStatus(); }
        catch (Exception ex) { Log.Write("auth: " + ex.Message); return null; }
        if (had && string.IsNullOrEmpty(State.AuthToken)) return "Вход закончился — войди снова";   // 1.5.0: 401 → выход, старым ключом не подключаемся
        if (Lock != null)       // 1.6.0: ключ привязан к другому устройству — не подключаемся, показываем перенос
        {
            ReportIncident(TelemetryGate.DeviceLocked, 0);   // 1.7.0: фон, не чаще раза в 10 минут
            Changed?.Invoke(LockEvent());
            return Api.S(Lock, "message");
        }
        if (st == null) return null;
        var state = Api.S(st, "state");
        if (AccessDenied(state))
        {
            var msg = Api.S(st, "message");
            Changed?.Invoke(new JsonObject { ["type"] = "account", ["state"] = state, ["message"] = msg });
            if (state is "no_account" or "relogin") Logout("войдите снова");
            return string.IsNullOrEmpty(msg) ? "Нет активной подписки" : msg;
        }
        return null;
    }

    /// <summary>
    /// 1.5.0: пока VPN включён — раз в 3 минуты спрашиваем статус. Ключ перевыпустили — ставим новый сами (UpdateSub
    /// переподключит, если старого сервера больше нет); подписка кончилась / заблокирован — выключаем VPN с понятной причиной,
    /// а не держим «Подключено» без трафика; 401 — полный выход.
    /// </summary>
    internal void WatchStatus()
    {
        if (string.IsNullOrEmpty(State.AuthToken) || Busy) return;
        var st = CheckStatus();
        if (st == null)
        {
            if (Lock != null)       // 1.6.0: ключ перенесли на другое устройство — этот ПК больше не привязан
            {
                Log.Write("status: ключ привязан к другому устройству — выключаю VPN");
                ReportIncident(TelemetryGate.DeviceLocked, 0);
                if (Running) Disconnect();
                Changed?.Invoke(LockEvent());
                FireError(Api.S(Lock, "message"));
            }
            return;
        }
        var state = Api.S(st, "state");
        if (AccessDenied(state))
        {
            var msg = Api.S(st, "message");
            Log.Write($"status: {state} — выключаю VPN");
            if (Running) Disconnect();
            Changed?.Invoke(new JsonObject { ["type"] = "account", ["state"] = state, ["message"] = msg });
            FireError(string.IsNullOrEmpty(msg) ? "Нет активной подписки" : msg);
            if (state is "no_account" or "relogin") Logout("войдите снова");
        }
    }

    /// <summary>
    /// 1.5.0: умный ввод — ключ vless://, ссылка подписки, код VPN-XXXX-XXXX, код восстановления SC-XXXXX-XXXXX или номер подписки.
    /// Сервер сам определяет тип (/v1/redeem). Номер — с подтверждением в Telegram (опрос до 5 минут).
    /// progress: {type:'redeem', stage:'busy|wait_tg|ok|error', message}.
    /// </summary>
    public void Redeem(string input, Action<JsonObject> progress)
    {
        JsonObject Ev(string stage, string msg) => new() { ["type"] = "redeem", ["stage"] = stage, ["message"] = msg ?? "" };
        input = (input ?? "").Trim();
        if (input.Length == 0) { progress(Ev("error", "Вставь ключ, код или номер подписки")); return; }
        var initialToken = State.AuthToken;
        progress(Ev("busy", ""));
        var body = new JsonObject { ["input"] = input, ["did"] = DeviceId, ["platform"] = "windows", ["device_name"] = Environment.MachineName };
        var (code, r) = Api.Post("redeem", body);
        if (code == 0) { progress(Ev("error", "Нет связи с сервером. Проверь интернет и повтори")); return; }
        if (r?["need"] is JsonValue && Api.S(r, "need") == "telegram")
        {
            var req = Api.S(r, "req");
            progress(Ev("wait_tg", Api.S(r, "message")));
            var until = DateTime.UtcNow.AddMinutes(5);
            bool confirmed = false;
            while (DateTime.UtcNow < until)
            {
                if (State.AuthToken != initialToken) { progress(Ev("error", "Вход уже изменился")); return; }
                Thread.Sleep(2000);
                var (c2, r2) = Api.Post("redeem/poll", new JsonObject { ["req"] = req });
                if (c2 == 0 || c2 == 429 || c2 >= 500 || r2 == null ||
                    (r2["wait"] is JsonValue pending && (!pending.TryGetValue<bool>(out var wait) || wait))) continue;
                code = c2; r = r2; confirmed = true;
                break;
            }
            if (!confirmed) { progress(Ev("error", "Время на подтверждение вышло — попробуй ещё раз")); return; }
        }
        var tok = Api.S(r, "token");
        if (code != 200 || string.IsNullOrEmpty(tok))
        {
            var err = Api.S(r, "error");
            progress(Ev("error", string.IsNullOrEmpty(err) ? "Не удалось войти — проверь, что вставил ключ или код целиком" : err));
            return;
        }
        lock (_gate)
        {
            if (initialToken != State.AuthToken) { progress(Ev("error", "Вход уже изменился")); return; }
            ChangeLogin(tok);
        }
        Log.Write($"auth: вход через умный ввод ({Api.S(r, "kind")})");
        TokenChanged?.Invoke(tok);
        var link = Api.S(r, "link");
        var st = Api.S(r, "state");
        if (AccessDenied(st))
        {
            ApplyStatus(r, tok);
            progress(Ev("error", Api.S(r, "message") is { Length: > 0 } msg ? msg : "Нет активной подписки"));
            return;
        }
        if (IsAllowedSubUrl(link) && (link != State.SubUrl || !HasSub))
        {
            var result = UpdateSub(link, Fetch, fromStatus: true, expectedToken: tok);
            if (!Api.B(result, "ok")) { progress(Ev("error", Api.S(result, "error"))); return; }
        }
        else { try { CheckStatus(); } catch { } }
        if (tok != State.AuthToken || Lock != null || !HasSub || st == "error")
        {
            progress(Ev("error", Api.S(Lock, "message") is { Length: > 0 } msg ? msg : "Список серверов недоступен. Обнови ключ"));
            return;
        }
        progress(Ev("ok", "Готово — можно подключаться"));
    }

    /// <summary>
    /// 1.6.0: «Перенести ключ на этот ПК» — POST /v1/rebind {confirm:true, device_id, device_name}. Сервер отзывает конфиг старого
    /// устройства и выдаёт ссылку подписки этому. true — перенесено (вызывающий включает подключение).
    /// progress: {type:'rebind', stage:'busy|ok|error', message}.
    /// </summary>
    public bool Rebind(Action<JsonObject> progress)
    {
        JsonObject Ev(string stage, string msg) => new() { ["type"] = "rebind", ["stage"] = stage, ["message"] = msg ?? "" };
        if (string.IsNullOrEmpty(State.AuthToken)) { progress(Ev("error", "Сначала войди в приложение")); return false; }
        progress(Ev("busy", ""));
        var body = new JsonObject
        {
            ["confirm"] = true, ["device_id"] = DeviceId, ["device_name"] = Environment.MachineName, ["platform"] = "windows"
        };
        var token = State.AuthToken;
        var (code, r) = Api.Post("rebind", body, token);
        if (code == 0 || code == 429 || code >= 500) { progress(Ev("error", "Сервер временно недоступен. Попробуй позже")); return false; }
        lock (_gate)
        {
            if (token != State.AuthToken) { progress(Ev("error", "Вход уже изменился")); return false; }
            if (TryLock(code, r))
            {
                progress(Ev("error", Api.S(Lock, "message")));
                Changed?.Invoke(LockEvent());
                return false;
            }
            if (IsRevoked(code, r))
            {
                progress(Ev("error", "Сессия закончилась — войди снова"));
                Logout("сессия закончилась");
                return false;
            }
        }
        var link = Api.S(r, "link");
        if (code != 200 || !Api.B(r, "ok") || string.IsNullOrEmpty(link))
        {
            var err = Api.S(r, "error");
            Log.Write($"rebind: не удалось ({code}) {Api.S(r, "code")} {err}");
            progress(Ev("error", string.IsNullOrEmpty(err) ? "Не удалось перенести ключ — попробуй ещё раз через минуту" : err));
            return false;
        }
        Lock = null;
        Log.Write("rebind: ключ перенесён на этот ПК");
        if (IsAllowedSubUrl(link))
        {
            var u = UpdateSub(link, Fetch, fromStatus: true, expectedToken: token);
            if (!Api.B(u, "ok"))
            {
                progress(Ev("error", Api.S(u, "error") is { Length: > 0 } e ? e : "Ключ перенесён, но список серверов не загрузился — нажми «Обновить ключ»"));
                return false;
            }
        }
        else
        {
            progress(Ev("error", "Ключ перенесён, но адрес подписки не распознан. Обнови ключ"));
            return false;
        }
        progress(Ev("ok", "Ключ перенесён на этот ПК"));
        return true;
    }

    /// <summary>Код для связки с Telegram: (код, ссылка на бота) или текст ошибки.</summary>
    public (string code, string url, string error) LinkCode()
    {
        if (string.IsNullOrEmpty(State.AuthToken)) return (null, null, "Сначала войди в приложение");
        var (c, r) = Api.Post("link", new JsonObject(), State.AuthToken);
        if (c == 200 && r?["ok"]?.GetValue<bool>() == true) return (Api.S(r, "code"), Api.S(r, "url"), null);
        return (null, null, Api.S(r, "error") is { Length: > 0 } e ? e : "Нет связи с сервером");
    }
}
