using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SiberiaConnect;

/// <summary>
/// Обновление приложения изнутри.
/// Сервер отдаёт dl/win.json (версия, SHA-256 установщика, подпись). Подпись ставит сборка GitHub ключом,
/// который хранится только в секретах GitHub. Здесь зашит открытый ключ: установщик запускается,
/// только если подпись верна и SHA-256 скачанного файла совпал. Взломанный сервер не сможет подсунуть чужой файл.
/// 1.4.0: фоновая проверка (Check), предварительная загрузка (Download) и запуск (Start) разделены,
/// чтобы приложение могло скачать и проверить обновление заранее и поставить его в удобный момент.
/// 1.10.0: проверка при запуске на заставке — чтение канала и загрузка ограничены по времени и отменяются («Позже»);
/// отказ/ошибка запоминаются на сеанс; защита от повторного и параллельного запуска установщика.
/// </summary>
internal static class Updater
{
    // Открытый ключ обновлений (ECDSA P-256). Закрытый — только в GitHub → Settings → Secrets → UPDATE_KEY.
    private const string PublicKey = @"-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEJtbsgSW0nbzyKlp8jluMlmB2AOr5
98jUoOCWQdHLJCSwsZiuQH/5xlXm4uBFIX9eyW3v2k/FFmzLdkBNZbQNNA==
-----END PUBLIC KEY-----";

    /// <summary>Запасной адрес раздачи — российское зеркало (тот же win.json и установщик; подпись и SHA-256 те же).</summary>
    public const string MirrorBase = "https://sibir-cloud-api.site/dl/";

    /// <summary>
    /// Адреса обновлений по порядку: основной, затем RU-зеркало (1.10.1: если основной недоступен без VPN или заблокирован —
    /// обновление всё равно скачается). Для проверки — SC_UPDATE_BASE, можно несколько через запятую.
    /// Подпись манифеста и SHA-256 установщика проверяются одинаково для любого адреса.
    /// </summary>
    internal static string[] Bases =>
        Environment.GetEnvironmentVariable("SC_UPDATE_BASE") is { Length: > 0 } b
            ? b.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.TrimEnd('/') + "/").ToArray()
            : new[] { $"https://{MainForm.Host}/app/dl/", MirrorBase };

    /// <summary>Адрес, с которого пришёл последний прочитанный манифест: установщик сначала берём оттуда же.</summary>
    private static string _manifestBase = "";

    /// <summary>Сколько ждём ответа канала на заставке. Дольше — открываем установленную версию.</summary>
    public static readonly TimeSpan GateBudget = TimeSpan.FromSeconds(6);
    /// <summary>Фоновая проверка (таймер, кнопка в кабинете).</summary>
    public static readonly TimeSpan BackgroundBudget = TimeSpan.FromSeconds(15);
    /// <summary>Повторная установка той же версии не раньше, чем через это время (защита от цикла перезапусков).</summary>
    private static readonly TimeSpan AttemptCooldown = TimeSpan.FromMinutes(10);

    public const string Cancelled = "cancelled";

    private static int _busy;
    private static string _readyFile = "";
    private static Mutex _updateMutex;

    /// <summary>Версия, чей установщик уже скачан и проверен (пусто — ничего не готово).</summary>
    public static string ReadyVersion { get; private set; } = "";

    /// <summary>Версия, от которой отказались или которая не скачалась в этом сеансе: повторно её не предлагаем и не ставим.</summary>
    public static string DeclinedVersion { get; private set; } = "";
    public static void Decline(string version) => DeclinedVersion = version ?? "";

    // Общая политика заставки и фонового таймера. Ручная проверка не зависит от переключателя.
    internal static bool AllowAutomatic(AppState state, string version = null) =>
        state.AutoUpdate && (version == null || version != DeclinedVersion);

    private static HttpClient Make(bool useProxy) => new(new HttpClientHandler
    {
        UseProxy = useProxy,
        AutomaticDecompression = DecompressionMethods.All,
        ServerCertificateCustomValidationCallback = Pinning.Check
    }) { Timeout = TimeSpan.FromMinutes(15) };

    private static readonly HttpClient Direct = Make(false);
    private static readonly HttpClient ViaSystem = Make(true);

    public sealed class Manifest
    {
        public string Version = "", Sha256 = "", Sig = "";
        public long Size;
    }

    public static int Cmp(string a, string b)
    {
        int[] P(string s) => (s ?? "").Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToArray();
        var x = P(a); var y = P(b);
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var d = (i < x.Length ? x[i] : 0) - (i < y.Length ? y[i] : 0);
            if (d != 0) return d > 0 ? 1 : -1;
        }
        return 0;
    }

    private static async Task<HttpResponseMessage> Get(string url, CancellationToken ct)
    {
        try
        {
            var r = await Direct.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (r.IsSuccessStatusCode) return r;
            r.Dispose();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { Log.Write("update direct: " + ex.Message); }
        ct.ThrowIfCancellationRequested();
        return await ViaSystem.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>Читает win.json. Весь обмен (прямой и через системный прокси) укладывается в <paramref name="budget"/>.</summary>
    public static async Task<Manifest> Fetch(TimeSpan? budget = null)
    {
        using var cts = new CancellationTokenSource(budget ?? BackgroundBudget);
        var bases = Bases;
        Exception last = null;
        for (var i = 0; i < bases.Length; i++)
        {
            // основной адрес не должен съесть весь бюджет: ему — не больше половины оставшегося, если есть запасной
            using var one = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            if (i < bases.Length - 1) one.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1500, (budget ?? BackgroundBudget).TotalMilliseconds / 2)));
            try
            {
                var m = await FetchFrom(bases[i], one.Token);
                // Временный или повреждённый JSON не означает «последняя версия».
                // Считать адрес рабочим только после проверки подписи, до сравнения версий.
                if (!Complete(m) || !Verify(m.Version, m.Sha256, m.Sig))
                    throw new InvalidDataException("Не удалось проверить подлинность обновления");
                _manifestBase = bases[i];
                if (i > 0) Log.Write($"update: канал прочитан с запасного адреса {bases[i]}");
                return m;
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                last = ex;
                Log.Write($"update: канал {bases[i]} недоступен: {ex.Message}");
            }
        }
        throw last ?? new OperationCanceledException();
    }

    private static async Task<Manifest> FetchFrom(string baseUrl, CancellationToken ct)
    {
        using var r = await Get(baseUrl + "win.json?" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct);
        r.EnsureSuccessStatusCode();
        var n = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
        string S(string k) { try { return n?[k]?.GetValue<string>() ?? ""; } catch { return ""; } }
        long L(string k) { try { return n?[k]?.GetValue<long>() ?? 0; } catch { return 0; } }
        return new Manifest { Version = S("version"), Sha256 = S("sha256").ToLowerInvariant(), Sig = S("sig"), Size = L("size") };
    }

    public static bool Verify(string version, string sha256, string sigB64)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportFromPem(PublicKey);
            var msg = Encoding.ASCII.GetBytes($"SiberiaConnect-Windows|{version}|{sha256.ToLowerInvariant()}");
            return ec.VerifyData(msg, Convert.FromBase64String(sigB64), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) { Log.Write("update verify: " + ex.Message); return false; }
    }

    /// <summary>Манифест полный (версия, SHA-256, подпись)?</summary>
    private static bool Complete(Manifest m) =>
        !string.IsNullOrEmpty(m.Version) && !string.IsNullOrEmpty(m.Sig) && m.Sha256.Length == 64;

    /// <summary>
    /// Проверка: на сервере версия выше текущей и подпись верна? Возвращает манифест, иначе null
    /// (обновлений нет, сервер недоступен, ответ некорректен или подпись не прошла).
    /// </summary>
    public static string LastError { get; private set; }
    public static async Task<Manifest> Check(TimeSpan? budget = null)
    {
        LastError = null;
        var (manifest, error) = await CheckResult(budget);
        LastError = error;
        return manifest;
    }

    // У позднего ответа после тайм-аута не должно быть возможности перезаписать ошибку следующего запроса.
    internal static async Task<(Manifest Manifest, string Error)> CheckResult(TimeSpan? budget = null)
    {
        if (AppInstance.Forbid("Updater.Check")) return (null, "Проверка недоступна в тестовом режиме");
        try
        {
            var m = await Fetch(budget);
            return (Cmp(m.Version, AppInfo.Version) > 0 ? m : null, null);
        }
        catch (Exception ex)
        {
            Log.Write("update check: " + ex.Message);
            return (null, ex is InvalidDataException ? ex.Message : "Нет связи с сервером обновлений");
        }
    }

    /// <summary>
    /// Скачать установщик и сверить SHA-256 с подписанным манифестом. null — файл готов,
    /// <see cref="Cancelled"/> — отменили («Позже»), иначе текст ошибки. Недокачанный файл удаляется.
    /// </summary>
    public static Task<string> Download(Manifest m, Action<int> progress, CancellationToken ct = default) =>
        DownloadBounded(m, progress, ct, TimeSpan.FromSeconds(20));

    internal static async Task<string> DownloadBounded(Manifest m, Action<int> progress,
        CancellationToken ct, TimeSpan idleLimit)
    {
        if (AppInstance.Forbid("Updater.Download")) return "Режим экземпляра: обновление запрещено";
        if (ct.IsCancellationRequested) return Cancelled;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return "Обновление уже скачивается";
        var file = Path.Combine(Path.GetTempPath(), "SiberiaConnect-Update.exe");
        var ok = false;
        try
        {
            if (ReadyVersion == m.Version && File.Exists(_readyFile) && HashOf(_readyFile) == m.Sha256)
            {
                ok = true;
                return null;
            }
            ReadyVersion = "";
            _readyFile = "";
            // сначала адрес, с которого прочитан манифест, затем остальные (основной ↔ RU-зеркало)
            var order = Bases.OrderBy(b => b == _manifestBase ? 0 : 1).ToArray();
            string err = "Нет адресов для загрузки обновления";
            foreach (var b in order)
            {
                ct.ThrowIfCancellationRequested();
                err = await DownloadFrom(b, m, file, progress, idleLimit, ct);
                if (err == null) break;
                Log.Write($"update: {b} — {err}; пробую следующий адрес");
            }
            ct.ThrowIfCancellationRequested();
            if (err != null) return err;
            _readyFile = file;
            ReadyVersion = m.Version;
            ok = true;
            Log.Write($"update: {m.Version} скачано, SHA-256 верен");
            return null;
        }
        catch (OperationCanceledException)
        {
            Log.Write("update: загрузка отменена");
            return Cancelled;
        }
        catch (Exception ex)
        {
            Log.Write("update: " + ex);
            return "Не удалось скачать обновление — проверь интернет и попробуй ещё раз";
        }
        finally
        {
            if (!ok) { try { File.Delete(file); } catch { } }
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>Скачать установщик с одного адреса и проверить размер и SHA-256. null — файл готов, иначе причина.</summary>
    private static async Task<string> DownloadFrom(string baseUrl, Manifest m, string file, Action<int> progress,
        TimeSpan idleLimit, CancellationToken user)
    {
        // ResponseHeadersRead ограничивает только получение заголовков. Отдельно ограничиваем
        // бездействие до следующего блока и общую длительность одной попытки.
        using var max = CancellationTokenSource.CreateLinkedTokenSource(user);
        max.CancelAfter(TimeSpan.FromMinutes(15));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(max.Token);
        var ct = idle.Token;
        try
        {
            try { File.Delete(file); } catch { }
            idle.CancelAfter(idleLimit);
            using (var r = await Get(baseUrl + "SiberiaConnect-Setup.exe?" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct))
            {
                r.EnsureSuccessStatusCode();
                var total = r.Content.Headers.ContentLength ?? m.Size;
                idle.CancelAfter(idleLimit);
                await using var src = await r.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
                var buf = new byte[81920];
                long done = 0; var last = -1;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    idle.CancelAfter(idleLimit);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0)
                    {
                        var p = (int)Math.Min(100, done * 100 / total);
                        if (p != last) { last = p; progress?.Invoke(p); }
                    }
                }
                if (m.Size > 0 && done != m.Size)
                {
                    Log.Write($"update: размер {done} ≠ {m.Size}");
                    return "Файл обновления скачан не полностью — обновление отменено";
                }
            }

            if (HashOf(file) != m.Sha256)
            {
                Log.Write("update: SHA-256 не совпал с подписанным манифестом");
                return "Файл обновления не совпал с подписью — обновление отменено";
            }
            return null;
        }
        catch (OperationCanceledException) when (!user.IsCancellationRequested)
        {
            return "Сервер не закончил загрузку вовремя";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            Log.Write($"update: {baseUrl}: {ex.Message}");
            return "Не удалось скачать обновление — проверь интернет и попробуй ещё раз";
        }
    }

    private static string HashOf(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string AttemptFile => Path.Combine(Paths.Data, "update-attempt.txt");

    /// <summary>
    /// После запуска: если установка прошла (версия не ниже той, что пытались поставить), снимаем отметку о попытке
    /// и удаляем скачанный установщик. Вызывается один раз при старте.
    /// </summary>
    public static void AfterStart()
    {
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), "SiberiaConnect-Update.exe");
            if (File.Exists(AttemptFile))
            {
                var ver = File.ReadAllText(AttemptFile).Split('|')[0];
                if (Cmp(AppInfo.Version, ver) >= 0) { File.Delete(AttemptFile); try { File.Delete(tmp); } catch { } }
            }
        }
        catch (Exception ex) { Log.Write("update after-start: " + ex.Message); }
    }

    /// <summary>
    /// Можно ли сейчас запускать установщик этой версии: не идёт ли уже другое обновление и не запускали ли её только что
    /// (если установщик тихо не сработал, без этой защиты приложение запускало бы его при каждом старте). null — можно.
    /// </summary>
    internal static string TryBeginInstall(string version)
    {
        try
        {
            _updateMutex ??= new Mutex(false, @"Local\SiberiaConnect.Update.v1");
            bool got;
            try { got = _updateMutex.WaitOne(0); }
            catch (AbandonedMutexException) { got = true; }
            if (!got) return "Обновление уже выполняется";
            if (File.Exists(AttemptFile))
            {
                var parts = File.ReadAllText(AttemptFile).Split('|');
                if (parts.Length == 2 && parts[0] == version && long.TryParse(parts[1], out var t)
                    && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(t) < AttemptCooldown)
                {
                    _updateMutex.ReleaseMutex();
                    return "Установка этой версии уже запускалась — повтори через несколько минут";
                }
            }
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(AttemptFile, $"{version}|{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            return null;
        }
        catch (Exception ex)
        {
            Log.Write("update guard: " + ex.Message);
            return null;      // защита не должна ломать обновление при сбое файловой системы
        }
    }

    internal static void EndInstall()
    {
        try { _updateMutex?.ReleaseMutex(); } catch { }
        try { File.Delete(AttemptFile); } catch { }
    }

    /// <summary>
    /// Запустить скачанный установщик (тихо: без окон, с закрытием старой копии и запуском новой, ключ и настройки остаются).
    /// Перед запуском файл проверяется ещё раз — между скачиванием и установкой его могли подменить.
    /// null — установщик запущен (приложение должно закрыться), иначе текст ошибки.
    /// </summary>
    public static string Start(Manifest m, bool reconnect)
    {
        var begun = false;
        try
        {
            if (AppInstance.Forbid("Updater.Start")) return "Режим экземпляра: установка запрещена";
            if (!Complete(m) || !Verify(m.Version, m.Sha256, m.Sig))
                return "Подпись обновления не прошла проверку — обновление отменено";
            if (Cmp(m.Version, AppInfo.Version) <= 0) return "У тебя уже последняя версия";
            if (ReadyVersion != m.Version || !File.Exists(_readyFile)) return "Файл обновления не найден — скачай заново";
            if (HashOf(_readyFile) != m.Sha256)
            {
                try { File.Delete(_readyFile); } catch { }
                ReadyVersion = "";
                Log.Write("update: файл изменился после скачивания — отмена");
                return "Файл обновления не совпал с подписью — обновление отменено";
            }
            var guard = TryBeginInstall(m.Version);
            if (guard != null) return guard;
            begun = true;
            Log.Write($"update: {AppInfo.Version} → {m.Version}, подпись и SHA-256 верны, запускаю установщик");
            var args = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-" + (reconnect ? " /scargs=--connect" : "");
            Process.Start(new ProcessStartInfo(_readyFile, args) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            Log.Write("update start: " + ex.Message);
            if (begun) EndInstall();
            return "Не удалось запустить установщик — попробуй ещё раз";
        }
    }

    /// <summary>Скачать (если ещё не скачано), проверить и запустить установщик. null — установщик запущен, иначе текст ошибки.</summary>
    public static async Task<string> Install(bool reconnect, Action<int> progress)
    {
        if (AppInstance.Forbid("Updater.Install")) return "Режим экземпляра: установка запрещена";
        try
        {
            var m = await Fetch(BackgroundBudget);
            if (Cmp(m.Version, AppInfo.Version) <= 0) return "У тебя уже последняя версия";
            var err = await Download(m, progress);
            if (err != null) return err;
            return Start(m, reconnect);
        }
        catch (InvalidDataException ex) { return ex.Message; }
        catch (Exception ex)
        {
            Log.Write("update: " + ex);
            return "Не удалось скачать обновление — проверь интернет и попробуй ещё раз";
        }
    }
}
