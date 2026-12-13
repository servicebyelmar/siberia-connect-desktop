using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SiberiaConnect;

// Isolated WinForms/WebView2 smoke. Never send test messages to a live account,
// request elevation, open Telegram, initiate a tunnel or change the system proxy.
internal static class Program
{
    private const string Code = "TEST-CODE-123";
    private const string InstanceId = "ci-webview";
    private const string Page = "https://desktop.example.invalid/app/";
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "sc-wv-" + Guid.NewGuid().ToString("N"));
    private static int result = 1;

    [STAThread]
    public static int Main()
    {
        if (Environment.GetCommandLineArgs().Length != 1) return 1;
        Environment.SetEnvironmentVariable("SC_INSTANCE", InstanceId);
        Environment.SetEnvironmentVariable("SC_DATA_ROOT", Root);
        Environment.SetEnvironmentVariable("SC_API_BASE", "http://127.0.0.1:1/app/api/v1/");
        Environment.SetEnvironmentVariable("SC_UPDATE_BASE", "http://127.0.0.1:1/");
        Directory.CreateDirectory(Root);
        using var timeout = new System.Threading.Timer(_ =>
        {
            Console.Error.WriteLine("FAIL WebView2: timeout");
            Environment.Exit(1);
        }, null, 90_000, Timeout.Infinite);
        Console.WriteLine("WebView2 Runtime: " + CoreWebView2Environment.GetAvailableBrowserVersionString());
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        using var form = new MainForm(autostart: true);
        form.Core.State.AutoRegDone = true;
        var pending = Path.Combine(Root, "SiberiaConnect." + InstanceId, "login.pending");
        if (!Directory.Exists(Path.GetDirectoryName(pending))) throw new Exception("Test profile not isolated");
        var appView = form.Controls.OfType<WebView2>().Single();
        int received = 0;
        appView.NavigationStarting += (_, e) =>
        {
            if (e.Uri == MainForm.Home + "&dl=" + Code) received++;
            // An additional guard on top of the application's SC_INSTANCE policy.
            if (e.Uri.StartsWith("https:") || e.Uri.StartsWith("http:")) e.Cancel = true;
        };
        Application.Idle += Start;
        Application.Run(form);
        return result;

        async void Start(object sender, EventArgs args)
        {
            Application.Idle -= Start;
            try
            {
                if (form.Visible || form.Core.HasSub) throw new Exception("Expected empty tray startup");
                File.WriteAllText(pending + ".tmp", Code);
                File.Move(pending + ".tmp", pending);
                await Until("tray deep link", async () =>
                    received == 1 && form.Visible && !File.Exists(pending) && appView.CoreWebView2 != null &&
                    await appView.ExecuteScriptAsync("document.querySelector('h1')?.textContent === 'Нет связи с Siberia Connect'") == "true");
                Console.WriteLine("PASS WebView2: tray startup, one synthetic deep link, offline page");
                await TestBridge();
                if (received != 1 || form.Core.Running || form.Core.HasSub) throw new Exception("Unexpected host state");
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAIL WebView2: " + ex); }
            finally { Application.Exit(); }
        }
    }

    private static async Task Until(string name, Func<Task<bool>> condition)
    {
        var deadline = Environment.TickCount64 + 25_000;
        do
        {
            if (await condition()) return;
            await Task.Delay(100);
        } while (Environment.TickCount64 < deadline);
        throw new TimeoutException(name);
    }

    private static string Resource(string name)
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream(name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static async Task TestBridge()
    {
        // This second control observes real WebMessageReceived events, without
        // dispatching the fixture's commands to the machine's VPN or shell.
        using var host = new Form { ClientSize = new Size(430, 820) };
        var web = new WebView2 { Dock = DockStyle.Fill };
        host.Controls.Add(web);
        host.Show();
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Root, "fixture"));
        await web.EnsureCoreWebView2Async(env);
        var cw = web.CoreWebView2;
        var messages = new List<string>();
        var requests = 0;
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        cw.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
        cw.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) =>
        {
            const string html = """
                <!doctype html><html class="win" lang="ru"><head><meta charset="utf-8"></head>
                <body><main class="wrap"><section class="on" id="s-profile"></section></main></body></html>
                """;
            if (e.Request.Uri == Page)
            {
                requests++;
                e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)),
                    200, "OK", "Content-Type: text/html; charset=utf-8");
            }
            else e.Response = env.CreateWebResourceResponse(null, 404, "Offline", "");
        };
        cw.WebMessageReceived += (_, e) =>
        {
            if (e.Source != Page) throw new Exception("Unexpected source");
            var msg = JsonNode.Parse(e.TryGetWebMessageAsString());
            messages.Add(msg["cmd"].GetValue<string>() + ":" + msg["args"].ToJsonString());
        };
        const string init = """{"appToken":"","deadTok":"old-test","deviceId":"fake","version":"test"}""";
        const string stub = """
            window.toast = () => {};
            window.H = v => String(v);
            window.dword = () => 'дней';
            window.showLogin = async () => {
                const b = document.createElement('button');
                b.id = 'lgbtn';
                b.onclick = () => SCNative.openExternal('https://desktop.example.invalid/telegram');
                document.body.appendChild(b);
            };
            """;
        await cw.AddScriptToExecuteOnDocumentCreatedAsync(stub + "\n" +
            Resource("Bridge.js").Replace("__INIT__", init) + "\n" + Resource("Compact.js"));
        cw.Navigate(Page);
        await Until("login screen", async () => await cw.ExecuteScriptAsync(
            "!!document.querySelector('#sc-auth.on:not(.hold) #sc-au-in') && !!document.querySelector('#sc-bot-theme') && typeof scNative === 'function'") == "true");
        const string commands = """
            (() => {
                const el = id => document.getElementById(id);
                el('sc-au-in').value = '\u200bSC-TEST-KEY  ';
                el('sc-au-go').click();
                if (!el('sc-au-open').disabled) return false;
                scNative({type:'redeem', stage:'error', message:'Ошибка'});
                if (el('sc-au-open').disabled) return false;
                el('sc-au-open').click();
                return true;
            })()
            """;
        if (await cw.ExecuteScriptAsync(commands) != "true") throw new Exception("Key/Telegram button state");
        await Until("key and Telegram", () => Task.FromResult(messages.Count >= 2));
        const string select = """
            (() => {
                localStorage.setItem('sc_tok','test');
                __scSnap({servers:[{guid:'fi'},{guid:'nl'}]});
                __scSnap({servers:[{guid:'fi'},{guid:'kz',name:'🇰🇿 Ирбис · Южный'}]});
                if (JSON.parse(SCNative.servers())[1].name !== '🇰🇿 Ирбис · Южный') return false;
                SCNative.select('kz'); SCNative.connect(); SCNative.disconnect();
                __scSnap({running:false,tun:false,tunActive:false,autoUpdate:true});
                document.querySelector('.sc-nav [data-k=settings]').click();
                const settings = document.getElementById('sc-settings');
                settings.querySelector("[onclick='scSetTun()']").click();
                if (!settings.textContent.includes('при подключении — весь компьютер')) return false;
                __scSnap({running:true,tun:false,tunActive:false});
                if (!settings.textContent.includes('работает системный прокси')) return false;
                __scSnap({running:true,tun:true,tunActive:true});
                if (!settings.textContent.includes('работает режим «Весь компьютер»')) return false;
                settings.querySelector("[onclick='scSetAu()']").click();
                settings.querySelector("[onclick='scCheckUpd()']").click();
                scNative({type:'update',stage:'none'});
                if (!settings.textContent.includes('Установлена последняя версия')) return false;
                localStorage.removeItem('sc_tok');
                return true;
            })()
            """;
        if (await cw.ExecuteScriptAsync(select) != "true") throw new Exception("Server replacement");
        var expected = new[] {
            "redeem:[\"SC-TEST-KEY\"]", "open:[\"https://desktop.example.invalid/telegram\"]",
            "authToken:[\"test\"]", "select:[\"kz\"]", "connect:[]", "disconnect:[]",
            "tunMode:[true]", "autoUpdate:[false]", "checkUpdate:[]", "authToken:[\"\"]"
        };
        await Until("native messages", () => Task.FromResult(messages.Count >= expected.Length));
        if (requests != 1 || !messages.SequenceEqual(expected)) throw new Exception("Unexpected bridge messages");
        Console.WriteLine("PASS WebView2: key, Telegram, account, KZ, select/connect/disconnect, modes, updates, logout");
    }
}
