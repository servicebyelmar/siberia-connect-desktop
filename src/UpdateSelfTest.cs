using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SiberiaConnect;

/// <summary>
/// CI: <c>SiberiaConnect.exe --selftest-update &lt;каталог результатов&gt;</c> (только в CI или с SC_ALLOW_SELFTEST=1; без SC_INSTANCE).
/// Проверка канала обновлений на локальном сервере 127.0.0.1: лимит времени, битые ответы, загрузка (размер, SHA-256, обрыв, отмена),
/// зеркала, отказ от автообновления, защита от повторной установки, ключ сети и память узла.
/// Подпись проверяется по публичному манифесту 1.10.1; приватный ключ и установщик не нужны.
/// Итог: update-ok.txt либо error.txt.
/// </summary>
internal static class UpdateSelfTest
{
    private static byte[] Body = Array.Empty<byte>();
    private static Func<HttpListenerContext, Task> Handler = _ => Task.CompletedTask;

    public static void Run(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new List<string>();
        try
        {
            // тест трогает общий временный файл обновления и отметку попытки — только в CI или с явным разрешением (SC_ALLOW_SELFTEST=1)
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" && Environment.GetEnvironmentVariable("SC_ALLOW_SELFTEST") != "1")
                throw new Exception("запуск только в CI или с SC_ALLOW_SELFTEST=1");
            if (AppInstance.Active) throw new Exception("запускать без SC_INSTANCE: в режиме экземпляра обновления запрещены");
            ExecuteAsync(report).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(dir, "update-ok.txt"), string.Join(Environment.NewLine, report));
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(dir, "error.txt"), string.Join(Environment.NewLine, report) + Environment.NewLine + ex);
        }
    }

    private static void Check(List<string> r, string name, bool ok)
    {
        r.Add((ok ? "PASS " : "FAIL ") + name);
        if (!ok) throw new Exception("не прошла проверка: " + name);
    }

    private static readonly Action NoSave = () => { };

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static async Task ExecuteAsync(List<string> r)
    {
        // ── версии ──
        Check(r, "версии: 1.10.0 > 1.9.4", Updater.Cmp("1.10.0", "1.9.4") > 0);
        Check(r, "версии: 1.9.4 = 1.9.4", Updater.Cmp("1.9.4", "1.9.4") == 0);
        Check(r, "версии: 1.9.4 < 1.10.0", Updater.Cmp("1.9.4", "1.10.0") < 0);

        var settings = new AppState { AutoUpdate = false };
        Check(r, "отключение действует и на заставке, и в фоне", !Updater.AllowAutomatic(settings) &&
            !Updater.AllowAutomatic(settings, "99.0.1"));
        settings.AutoUpdate = true;
        Check(r, "автоматическое скачивание только при согласии", Updater.AllowAutomatic(settings, "99.0.1"));
        // Public release fixture: signed-win-125/signed/update.json. No signing in tests.
        const string hash101 = "1ebb394bcd03e15933b39e8a971741687a07677b9641d1b4edde7e0075ec495d";
        const string signature101 = "MEYCIQDH8uHlxp3Dc0k5XtGbJUnMEthGr4sq3cXUQsytN7F+9QIhAO8amnWRehEHxkYrxzvgEzGt+9b7WQQUV3uwPcUvHq0+";
        Check(r, "подпись 1.10.1 верна только для исходной версии и хеша",
            Updater.Verify("1.10.1", hash101, signature101) && !Updater.Verify("1.10.2", hash101, signature101) &&
            !Updater.Verify("1.10.1", new string('b', 64), signature101));

        // ── локальный сервер ──
        var port = FreePort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext c;
                try { c = await listener.GetContextAsync(); } catch { break; }
                _ = Task.Run(async () => { try { await Handler(c); } catch { try { c.Response.Abort(); } catch { } } });
            }
        });
        Environment.SetEnvironmentVariable("SC_UPDATE_BASE", prefix);
        try
        {
            // ответ не приходит: проверка укладывается в бюджет
            Handler = async _ => await Task.Delay(30_000);
            var t0 = Environment.TickCount64;
            var m = await Updater.Check(TimeSpan.FromSeconds(1));
            var took = Environment.TickCount64 - t0;
            Check(r, $"сервер молчит: проверка вернулась за {took} мс (≤ 3000)", m == null && took < 3000);
            Check(r, "сервер молчит: сообщение «нет связи»", Updater.LastError != null);

            // мусор вместо win.json (например, страница провайдера)
            Handler = async c => { await Write(c, 200, Encoding.UTF8.GetBytes("<html>captive portal</html>")); };
            Check(r, "мусор вместо win.json → null", await Updater.Check(TimeSpan.FromSeconds(3)) == null);

            // 503
            Handler = async c => { await Write(c, 503, Array.Empty<byte>()); };
            Check(r, "ответ 503 → null", await Updater.Check(TimeSpan.FromSeconds(3)) == null);

            // манифест с чужой подписью не принимается
            Handler = async c => await Write(c, 200, Encoding.UTF8.GetBytes(
                $"{{\"version\":\"99.0.0\",\"sha256\":\"{new string('a', 64)}\",\"sig\":\"MEUCIQ==\",\"size\":10}}"));
            Check(r, "неверная подпись → ошибка, а не «установлена последняя версия»",
                await Updater.Check(TimeSpan.FromSeconds(3)) == null && Updater.LastError != null);

            // ── загрузка ──
            Body = new byte[2_000_000];
            new Random(7).NextBytes(Body);
            var good = new Updater.Manifest { Version = "99.0.1", Sha256 = Hex(Body), Size = Body.Length };
            Handler = async c => await Write(c, 200, Body);
            var pct = new List<int>();
            Check(r, "загрузка: размер и SHA-256 верны → готово", await Updater.Download(good, p => pct.Add(p)) == null);
            Check(r, "загрузка: прогресс дошёл до 100", pct.Count > 0 && pct[^1] == 100);
            Check(r, "загрузка: версия готова к установке", Updater.ReadyVersion == "99.0.1");

            var bad = new Updater.Manifest { Version = "99.0.2", Sha256 = new string('0', 64), Size = Body.Length };
            var tmp = Path.Combine(Path.GetTempPath(), "SiberiaConnect-Update.exe");
            Check(r, "загрузка: чужой SHA-256 → отказ", await Updater.Download(bad, null) != null);
            Check(r, "загрузка: после отказа файла нет", !File.Exists(tmp));

            var wrongSize = new Updater.Manifest { Version = "99.0.3", Sha256 = Hex(Body), Size = Body.Length + 10 };
            Check(r, "загрузка: размер не совпал → отказ", await Updater.Download(wrongSize, null) != null);
            Check(r, "загрузка: после отказа по размеру файла нет", !File.Exists(tmp));

            // обрыв: сервер обещает больше, чем отдаёт
            Handler = async c =>
            {
                c.Response.ContentLength64 = Body.Length;
                await c.Response.OutputStream.WriteAsync(Body.AsMemory(0, 500_000));
                c.Response.Abort();
            };
            var cut = new Updater.Manifest { Version = "99.0.4", Sha256 = Hex(Body), Size = Body.Length };
            Check(r, "обрыв посреди загрузки → отказ", await Updater.Download(cut, null) != null);
            Check(r, "обрыв: недокачанного файла нет", !File.Exists(tmp));

            // отмена («Позже»)
            Handler = async c =>
            {
                c.Response.ContentLength64 = Body.Length;
                await c.Response.OutputStream.WriteAsync(Body.AsMemory(0, 100_000));
                await c.Response.OutputStream.FlushAsync();
                await Task.Delay(20_000);
            };
            using var cancel = new CancellationTokenSource();
            var dl = Updater.Download(new Updater.Manifest { Version = "99.0.5", Sha256 = Hex(Body), Size = Body.Length }, null, cancel.Token);
            await Task.Delay(700);
            var tc = Environment.TickCount64;
            cancel.Cancel();
            var res = await dl;
            Check(r, "«Позже»: загрузка прервана", res == Updater.Cancelled);
            Check(r, "«Позже»: быстро (≤ 2 с)", Environment.TickCount64 - tc < 2000);
            Check(r, "«Позже»: файла нет", !File.Exists(tmp));

            // Первые байты пришли, затем тело зависло. Это ошибка адреса, а не отказ пользователя.
            var idle = TimeSpan.FromMilliseconds(850);
            var stalled = new Updater.Manifest { Version = "99.0.6", Sha256 = Hex(Body), Size = Body.Length };
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var watch = Environment.TickCount64;
            var result = await Updater.DownloadBounded(stalled, null, guard.Token, idle);
            Check(r, "пауза после заголовков ограничена, незаконченный файл удалён",
                result != null && result != Updater.Cancelled && !File.Exists(tmp) &&
                Updater.ReadyVersion == "" && Environment.TickCount64 - watch < 5000);

            int primary = 0, mirror = 0;
            Environment.SetEnvironmentVariable("SC_UPDATE_BASE", prefix + "main/," + prefix + "backup/");
            Handler = async c =>
            {
                if (c.Request.Url.AbsolutePath.StartsWith("/main/"))
                {
                    Interlocked.Increment(ref primary);
                    c.Response.ContentLength64 = Body.Length;
                    await c.Response.OutputStream.WriteAsync(Body.AsMemory(0, 100_000));
                    await c.Response.OutputStream.FlushAsync();
                    await Task.Delay(20_000);
                }
                else
                {
                    Interlocked.Increment(ref mirror);
                    await Write(c, 200, Body);
                }
            };
            result = await Updater.DownloadBounded(stalled, null, guard.Token, idle);
            Check(r, "застрял основной адрес → зеркало, SHA-256 и размер проверены",
                result == null && primary == 1 && mirror == 1 && File.Exists(tmp) && Hex(File.ReadAllBytes(tmp)) == stalled.Sha256);
            using var later = new CancellationTokenSource();
            var another = new Updater.Manifest { Version = "99.0.7", Sha256 = Hex(Body), Size = Body.Length };
            result = await Updater.DownloadBounded(another, _ => later.Cancel(), later.Token, idle);
            Check(r, "пользователь отменил загрузку: зеркало не запрашиваем",
                result == Updater.Cancelled && primary == 2 && mirror == 1 && !File.Exists(tmp));
            Handler = async c =>
            {
                if (c.Request.Url.AbsolutePath.StartsWith("/main/")) await Write(c, 503, Array.Empty<byte>());
                else await Write(c, 200, Encoding.UTF8.GetBytes(
                    $"{{\"version\":\"1.10.1\",\"sha256\":\"{hash101}\",\"sig\":\"{signature101}\"}}"));
            };
            var viaMirror = await Updater.Fetch(TimeSpan.FromSeconds(5));
            Check(r, "основной манифест недоступен → подписанный ответ зеркала",
                viaMirror.Version == "1.10.1" && Updater.Verify(viaMirror.Version, viaMirror.Sha256, viaMirror.Sig));
            foreach (var broken in new[] { "{}", $"{{\"version\":\"99.0.0\",\"sha256\":\"{hash101}\",\"sig\":\"{signature101}\"}}" })
            {
                Handler = async c => await Write(c, 200, Encoding.UTF8.GetBytes(c.Request.Url.AbsolutePath.StartsWith("/main/")
                    ? broken : $"{{\"version\":\"1.10.1\",\"sha256\":\"{hash101}\",\"sig\":\"{signature101}\"}}"));
                Check(r, "повреждённому манифесту не доверяем, берём проверенный с зеркала",
                    (await Updater.Fetch(TimeSpan.FromSeconds(5))).Version == "1.10.1");
            }
            Check(r, "подписанная прежняя версия не вызывает откат",
                await Updater.Check(TimeSpan.FromSeconds(5)) == null && Updater.LastError == null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SC_UPDATE_BASE", null);
            cts.Cancel();
            listener.Close();
        }

        // ── отказ на сеанс ──
        Updater.Decline("99.0.9");
        Check(r, "отказ запоминается на сеанс", Updater.DeclinedVersion == "99.0.9" &&
            !Updater.AllowAutomatic(settings, "99.0.9") && Updater.AllowAutomatic(settings, "99.0.10"));

        // ── защита от повторной установки ──
        Updater.EndInstall();
        Check(r, "установка: первая попытка разрешена", Updater.TryBeginInstall("99.1.0") == null);
        Check(r, "установка: та же версия сразу снова — отказ", Updater.TryBeginInstall("99.1.0") != null);
        Updater.EndInstall();
        Check(r, "установка: после сброса отметки снова можно", Updater.TryBeginInstall("99.1.0") == null);
        Updater.EndInstall();

        // ── ключ сети ──
        var wifiA = NetKey.Make("wifi", "192.168.1.1", "192.168.1.0/24");
        Check(r, "сеть: ключ строится", wifiA != null && wifiA.StartsWith("wifi-"));
        Check(r, "сеть: тот же Wi-Fi — тот же ключ", wifiA == NetKey.Make("wifi", "192.168.1.1", "192.168.1.0/24"));
        Check(r, "сеть: другой Wi-Fi — другой ключ", wifiA != NetKey.Make("wifi", "192.168.0.1", "192.168.0.0/24"));
        Check(r, "сеть: кабель и Wi-Fi с теми же адресами — разные ключи", wifiA != NetKey.Make("eth", "192.168.1.1", "192.168.1.0/24"));
        Check(r, "сеть: адреса в ключ не попадают", !wifiA.Contains("192"));
        Check(r, "сеть: нет шлюза → без ключа", NetKey.Make("wifi", "", "192.168.1.0/24") == null && NetKey.Make("wifi", null, null) == null);
        Check(r, "сеть: неизвестный тип → без ключа", NetKey.Make("bluetooth", "1.1.1.1", "1.1.1.0/24") == null);
        Check(r, "сеть: подсеть /24", NetKey.Subnet(IPAddress.Parse("192.168.1.57"), 24) == "192.168.1.0/24");
        Check(r, "сеть: подсеть /20", NetKey.Subnet(IPAddress.Parse("10.20.37.5"), 20) == "10.20.32.0/20");

        // ── память узла ──
        var st = new AppState();
        Check(r, "память: пусто → нет записи", NodeMemory.RecallGuid(st, wifiA) == null && NodeMemory.RecallGuid(st, null) == null);
        NodeMemory.Remember(st, wifiA, "g1", "name-g1", NoSave);
        Check(r, "память: запомнили", NodeMemory.RecallGuid(st, wifiA) == "g1");
        var other = NetKey.Make("wifi", "10.0.0.1", "10.0.0.0/24");
        Check(r, "память: другая сеть не видит чужую запись", NodeMemory.RecallGuid(st, other) == null);
        NodeMemory.Remember(st, wifiA, "g2", "name-g2", NoSave);
        Check(r, "память: запись обновляется, дублей нет", NodeMemory.RecallGuid(st, wifiA) == "g2" && st.NetNodes.Count == 1);
        NodeMemory.Remember(st, null, "g3", "name-g3", NoSave);
        Check(r, "память: неопознанная сеть ничего не пишет", st.NetNodes.Count == 1);
        // ссылка узла сменилась (другой GUID), имя прежнее — запись находит узел по имени; узла нет в списке — null
        var byName = NodeMemory.Recall(st, wifiA, new[] { new ServerItem { Guid = "новый-guid", Name = "name-g2" } });
        Check(r, "память: узел найден по имени, если его GUID сменился", byName != null && byName.Guid == "новый-guid");
        var dup = NodeMemory.Recall(st, wifiA, new[] { new ServerItem { Guid = "d1", Name = "name-g2" }, new ServerItem { Guid = "d2", Name = "name-g2" } });
        Check(r, "память: одноимённых узлов несколько и GUID сменился → null (обычный автовыбор)", dup == null);
        Check(r, "память: GUID прежний при одноимённых узлах → тот же узел", NodeMemory.Recall(st, wifiA, new[] { new ServerItem { Guid = "g2", Name = "name-g2" }, new ServerItem { Guid = "d2", Name = "name-g2" } })?.Guid == "g2");
        Check(r, "память: узла нет в списке → null", NodeMemory.Recall(st, wifiA, new[] { new ServerItem { Guid = "x", Name = "другой" } }) == null);
        Check(r, "память: по прежнему GUID находит тот же узел", NodeMemory.Recall(st, wifiA, new[] { new ServerItem { Guid = "g2", Name = "переименован" } })?.Guid == "g2");
        NodeMemory.Forget(st, wifiA, NoSave);
        Check(r, "память: узел забыт", NodeMemory.RecallGuid(st, wifiA) == null);
        for (var i = 0; i < 30; i++) NodeMemory.Remember(st, NetKey.Make("wifi", $"10.1.{i}.1", $"10.1.{i}.0/24"), "g" + i, "n" + i, NoSave);
        Check(r, "память: не больше 20 сетей", st.NetNodes.Count == 20);
        Check(r, "память: вытесняется самая старая", NodeMemory.RecallGuid(st, NetKey.Make("wifi", "10.1.0.1", "10.1.0.0/24")) == null
            && NodeMemory.RecallGuid(st, NetKey.Make("wifi", "10.1.29.1", "10.1.29.0/24")) == "g29");
        // состояние старой версии (без поля) читается как пустой список
        var old = System.Text.Json.JsonSerializer.Deserialize<AppState>("{\"SubUrl\":\"x\"}");
        Check(r, "состояние старой версии читается", old != null && old.NetNodes != null && old.NetNodes.Count == 0);
    }

    private static async Task Write(HttpListenerContext c, int code, byte[] body)
    {
        c.Response.StatusCode = code;
        c.Response.ContentLength64 = body.Length;
        if (body.Length > 0) await c.Response.OutputStream.WriteAsync(body);
        c.Response.Close();
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
