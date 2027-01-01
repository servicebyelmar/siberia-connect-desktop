using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace SiberiaConnect;

public sealed class MainForm : Form
{
    public const string Host = "sibirapp.duckdns.org";
    public static readonly string Home = $"https://{Host}/app/?native=1&os=windows";
    public static MainForm Instance { get; private set; }

    public VpnCore Core { get; }

    private readonly WebView2 _web;
    private readonly NotifyIcon _tray = new();
    private readonly System.Windows.Forms.Timer _stats = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _nodeLatencyTimer = new() { Interval = 20000 };
    private readonly System.Threading.Timer _refresh;
    private readonly Icon _iconOn = AppInfo.LoadIcon(true);
    private readonly Icon _iconOff = AppInfo.LoadIcon(false);
    private ToolStripMenuItem _miToggle;
    private bool _allowShow;
    private bool _exiting;
    private bool _ready;
    private bool _webStarted;
    private int _nodeLatencyQueued;
    private bool _glass;   // 1.1.0: Mica/Acrylic включён

    private readonly SplashPanel _splash;
    private readonly System.Windows.Forms.Timer _splashWatch = new() { Interval = 1000 };
    private readonly Stopwatch _splashClock = new();

    // 1.10.0: проверка обновлений на заставке при запуске. Пока она идёт, заставка остаётся, а автоподключение ждёт.
    private bool _gateStarted, _gateDone, _hideWhenGateDone, _pendingConnect, _gateOffline;
    private readonly bool _startedAutostart;

    public MainForm(bool autostart, bool connectNow = false)
    {
        Instance = this;
        _startedAutostart = autostart;
        _allowShow = !autostart;
        Updater.AfterStart();   // установка прошла — снимаем отметку о попытке и чистим скачанный установщик

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = AppInstance.Active ? $"Siberia Connect [{AppInstance.Id}]" : "Siberia Connect";
        Icon = _iconOn;
        BackColor = WindowFx.Brand;
        StartPosition = FormStartPosition.CenterScreen;
        // 1.4.0: компактное вертикальное окно «одна кнопка»; размер задаётся при 100% масштаба и растёт по DPI
        // бесрамочное окно со скруглёнными углами: шапку и кнопку × рисует сама страница (Compact.js)
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        ClientSize = new Size(430, 820);
        MinimumSize = new Size(360, 480);
        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = WindowFx.Brand, Visible = false };
        Controls.Add(_web);
        // Показываем заставку, пока WebView2 не загрузил интерфейс.
        _splash = new SplashPanel();
        Controls.Add(_splash);
        _splash.BringToFront();
        _splashWatch.Tick += (_, _) =>
        {
            if (_splash == null || !_splash.Visible) { _splashWatch.Stop(); return; }
            if (_updM != null) return;   // идёт скачивание/установка обновления — ждём прогресс
            if (_splashClock.Elapsed < TimeSpan.FromSeconds(5)) return;
            _splashWatch.Stop();
            Log.Write("splash: watchdog 5s — открываю интерфейс без ожидания");
            HideSplash(true);
        };
        ResumeLayout(false);

        Core = new VpnCore();
        Core.Changed += ev => Ui(() => OnCoreEvent(ev));
        Core.TokenChanged += t => Ui(() => PushToken(t));
        Core.LoggedOut += r => Ui(() => OnLoggedOut(r));
        Telemetry.Incident += code => Ui(() => Emit(new JsonObject { ["type"] = "incident", ["code"] = code }));   // 1.7.0: код обращения → плашка «Написать в поддержку»

        SetupTray();
        StartUpdateTimer();
        _stats.Tick += (_, _) => PushStats();
        _nodeLatencyTimer.Tick += (_, _) => QueueNodeLatency();
        _nodeLatencyTimer.Start();
        _refresh = new System.Threading.Timer(_ =>
        {
            try
            {
                var before = Core.State.Servers.Count;
                Core.RefreshIfDue();
                if (Core.State.Servers.Count != before) Ui(PushSnapshot);
            }
            catch (Exception ex) { Log.Write("refresh: " + ex.Message); }
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(20));

        SystemEvents.SessionEnding += (_, _) => Core.Shutdown();
        // 1.5.0: после сна и при смене сети (Wi-Fi ↔ кабель ↔ модем) туннель проверяется сразу
        SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == PowerModes.Resume) { Telemetry.NoteResume(); Core.Kick("выход из сна", 5000); } };
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            Core.InvalidateNodeLatency();
            Core.Kick("смена сети", 4000);
        };

        if (Core.HasSub && (connectNow || (autostart && Core.State.AutoStart)))
        {
            // окно открыто пользователем — подключаемся после проверки обновления (установщик остановил бы туннель);
            // скрытый автозапуск в трей заставки не показывает и подключается сразу
            if (_allowShow && !UiPreview) _pendingConnect = true;
            else Task.Run(Core.Connect);
        }
        // после обновления автозапуск мог быть снят старой версией — возвращаем
        if (Core.State.AutoStart && (Elevation.IsAdmin || !Core.State.TunMode)) AutoStart.Set(true, Core.State.TunMode);

        // link_v1: нажали «Открыть Siberia Connect» на странице входа, а приложение уже запущено
        try
        {
            Directory.CreateDirectory(Paths.Data);
            _dlWatch = new FileSystemWatcher(Paths.Data, Path.GetFileName(Paths.PendingLogin))
                { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            FileSystemEventHandler h = (_, _) => { try { BeginInvoke(new Action(OpenPendingLogin)); } catch { } };
            _dlWatch.Created += h;
            _dlWatch.Changed += h;
            _dlWatch.Renamed += (_, _) => { try { BeginInvoke(new Action(OpenPendingLogin)); } catch { } };
            _dlWatch.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Write("deeplink watch: " + ex.Message); }
    }

    private FileSystemWatcher _dlWatch;

    private void OpenPendingLogin()
    {
        var c = DeepLink.Take();
        if (c == null) return;
        ShowFromTray();
        try { _web.CoreWebView2?.Navigate(Home + "&dl=" + c); } catch { }
    }

    // ───────────────────────── Окно ─────────────────────────

    protected override void SetVisibleCore(bool value)
    {
        if (!_allowShow)
        {
            value = false;
            if (!IsHandleCreated) CreateHandle();
        }
        base.SetVisibleCore(value);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x00020000;   // WS_MINIMIZEBOX: без рамки окно всё равно сворачивается кликом по значку на панели задач
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyBackdrop();
        ApplyShape();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyShape();
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    /// <summary>1.10.6: окно прямоугольное — один тёмный фон на весь экран, без прозрачных углов с фотографией рабочего стола.</summary>
    private void ApplyShape()
    {
        if (!IsHandleCreated) return;
        try { Region = null; }
        catch (Exception ex) { Log.Write("shape: " + ex.Message); }
    }

    // ───────────────────────── 1.1.0: стекло Windows 11 ─────────────────────────

    private void ApplyBackdrop()
    {
        if (!IsHandleCreated) return;
        _glass = WindowFx.Apply(Handle, WindowFx.Off);   // 1.4.0: окно без рамки — сплошной фон, без Mica/Acrylic
        // чёрный фон формы под расширенной рамкой DWM = прозрачный → видно Mica/Acrylic
        BackColor = _glass ? Color.Black : WindowFx.Brand;
        try { _web.DefaultBackgroundColor = _glass ? Color.Transparent : WindowFx.Brand; }
        catch (Exception ex) { Log.Write("web background: " + ex.Message); }
        Invalidate(true);
    }

    // ───────────────────────── 1.3.0: вход и связка с Telegram ─────────────────────────

    private async void PushToken(string token)
    {
        PushSnapshot();
        if (string.IsNullOrEmpty(token)) return;            // выход идёт через OnLoggedOut
        await RefreshBridge();                              // следующая загрузка страницы получит уже новый вход
        var js = System.Text.Json.JsonSerializer.Serialize(token);
        Exec($"try{{if(localStorage.getItem('sc_tok')!=={js}){{localStorage.setItem('sc_tok',{js});location.reload();}}}}catch(e){{}}");
    }

    private string _bridgeId;

    /// <summary>
    /// 1.5.0: скрипт моста получает снимок состояния при регистрации. Раньше он регистрировался один раз при запуске,
    /// и после выхода/смены ключа каждая перезагрузка страницы получала старый токен и клала его обратно в кабинет.
    /// </summary>
    private async Task RefreshBridge()
    {
        var cw = _web.CoreWebView2;
        if (cw == null || !_ready) return;
        try
        {
            if (_bridgeId != null) cw.RemoveScriptToExecuteOnDocumentCreated(_bridgeId);
            _bridgeId = await cw.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript());
        }
        catch (Exception ex) { Log.Write("bridge: " + ex.Message); }
    }

    /// <summary>
    /// 1.5.0: любой выход (кнопка, 401, аккаунт удалён) — закрыть все дочерние окна, стереть данные страницы
    /// (localStorage, cookie, кэш), обновить мост и открыть кабинет заново (экран входа).
    /// </summary>
    private async void OnLoggedOut(string reason)
    {
        foreach (var f in Application.OpenForms.Cast<Form>().Where(f => f != this).ToList())
        {
            try { f.Close(); } catch { }
        }
        PushSnapshot();
        var cw = _web.CoreWebView2;
        if (cw != null && _ready)
        {
            // Сначала заменяем текущий DOM единым ледяным экраном перехода. Это исключает
            // вспышку старого кабинета или белого шаблона, пока очищается профиль WebView2.
            try
            {
                cw.NavigateToString("<!doctype html><html><head><meta charset='utf-8'><style>html,body{margin:0;height:100%;background:#090E17;color:#DCEBFF;font-family:Segoe UI, sans-serif}main{height:100%;display:grid;place-items:center;text-align:center}img{width:128px;height:128px;border-radius:50%;object-fit:cover;box-shadow:0 0 42px rgba(56,189,248,.32)}p{margin-top:18px;font-size:14px;color:#8FA7B7}</style></head><body><main><div><img src='https://sc-assets.local/wolf-idle.webp' alt=''><p>Открываем экран входа…</p></div></main></body></html>");
            }
            catch { }
            try
            {
                await cw.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllDomStorage | CoreWebView2BrowsingDataKinds.Cookies |
                                                        CoreWebView2BrowsingDataKinds.CacheStorage | CoreWebView2BrowsingDataKinds.DiskCache);
            }
            catch (Exception ex) { Log.Write("logout web: " + ex.Message); }
            await RefreshBridge();
            try { cw.Navigate(Home); } catch { }
        }
        UpdateTray();
        if (reason != "кабинет")
            Notify("Вы вышли из аккаунта (" + reason + "). Войдите снова: ключ, код или Telegram", true);
    }

    private void LinkTelegram()
    {
        Task.Run(() =>
        {
            var (code, url, err) = Core.LinkCode();
            Ui(() =>
            {
                if (err != null) { Notify(err, true); return; }
                if (!string.IsNullOrEmpty(url)) OpenExternal(url);
                _tray.ShowBalloonTip(8000, "Связать с Telegram",
                    $"Открыл бота. Если не открылся — отправь ему: /link {code} (код действует 10 минут)", ToolTipIcon.None);
            });
        });
    }

    /// <summary>1.2.0: включить «Авто» или вернуться к ручному выбору (остаёмся на текущем сервере).</summary>
    private void SetAutoMode(bool on)
    {
        if (on) { Core.Select(VpnCore.AutoGuid); return; }
        var keep = Core.Running && !string.IsNullOrEmpty(Core.ActiveGuid) ? Core.ActiveGuid : Core.State.Selected;
        if (!Core.State.Servers.Any(x => x.Guid == keep)) keep = Core.State.Servers.FirstOrDefault()?.Guid;
        if (keep != null) Core.Select(keep);
    }

    private void SetBackdrop(string mode)
    {
        Core.State.Backdrop = WindowFx.Normalize(mode);
        Core.State.Save();
        ApplyBackdrop();
        PushSnapshot();
        Log.Write("backdrop: " + Core.State.Backdrop + (_glass ? " (включён)" : " (не поддерживается — обычное окно)"));
    }

    // ───────────────────────── 1.1.0: зашифрованная копия настроек ─────────────────────────

    private void Notify(string text, bool error = false)
    {
        if (_ready && Visible) Emit(new JsonObject { ["type"] = "toast", ["text"] = text });
        else _tray.ShowBalloonTip(4000, "Siberia Connect", text, error ? ToolTipIcon.Warning : ToolTipIcon.None);
    }

    private void BackupSave()
    {
        ShowFromTray();
        if (!Core.HasSub)
        {
            MessageBox.Show(this, "Сохранять пока нечего — сначала войди в Siberia Connect.", "Резервная копия",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string path;
        using (var dlg = new SaveFileDialog
        {
            Title = "Сохранить копию настроек Siberia Connect",
            Filter = Backup.Filter,
            DefaultExt = Backup.Ext,
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"SiberiaConnect-{DateTime.Now:yyyy-MM-dd}.{Backup.Ext}",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            path = dlg.FileName;
        }
        string pass;
        using (var pw = new PasswordDialog("Пароль для копии",
                   "Придумай пароль. Копия зашифрована: без пароля её не открыть. Мы пароль не храним и не сможем подсказать.", true))
        {
            if (pw.ShowDialog(this) != DialogResult.OK) return;
            pass = pw.Password;
        }
        var json = Backup.ToJson(Core.State);
        Task.Run(() =>
        {
            try
            {
                var bytes = Backup.Seal(json, pass);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, path, true);
                Log.Write("backup: копия сохранена");
                Ui(() => Notify("✅ Копия сохранена: " + Path.GetFileName(path)));
            }
            catch (Exception ex)
            {
                Log.Write("backup save: " + ex.Message);
                Ui(() => Notify("Не удалось сохранить копию: " + ex.Message, true));
            }
        });
    }

    private void BackupRestore()
    {
        ShowFromTray();
        byte[] data;
        using (var dlg = new OpenFileDialog
        {
            Title = "Восстановить настройки Siberia Connect",
            Filter = Backup.Filter,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                if (new FileInfo(dlg.FileName).Length > 4_000_000) throw new InvalidDataException("Это не резервная копия Siberia Connect");
                data = File.ReadAllBytes(dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Резервная копия", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        string pass;
        using (var pw = new PasswordDialog("Восстановление из копии", "Введи пароль, который задавал при сохранении копии.", false))
        {
            if (pw.ShowDialog(this) != DialogResult.OK) return;
            pass = pw.Password;
        }
        Task.Run(() =>
        {
            Backup.Data d;
            try { d = Backup.FromJson(Backup.Open(data, pass)); }
            catch (CryptographicException) { Ui(() => Notify("Неверный пароль или файл копии повреждён", true)); return; }
            catch (Exception ex) { Ui(() => Notify(ex.Message, true)); return; }
            var r = Core.RestoreBackup(d);
            var fresh = r["ok"]?.GetValue<bool>() == true;
            Ui(() =>
            {
                AutoStart.Set(Core.State.AutoStart, Core.State.TunMode);
                ApplyBackdrop();
                PushSnapshot();
                Notify(fresh ? "✅ Настройки восстановлены, список серверов обновлён"
                             : "✅ Настройки восстановлены. Список серверов обновится, когда появится связь");
            });
        });
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        FitToScreen();
        StartWeb();
        _ = RunStartupGate();
        _splashClock.Restart();
        _splashWatch.Start();
    }

    /// <summary>
    /// 1.10.0: проверка обновления на заставке. Канал читается не дольше <see cref="Updater.GateBudget"/>; нет сети,
    /// сервер недоступен или ответ некорректен — открываем установленную версию. Есть обновление — скачиваем с прогрессом,
    /// проверяем подпись и SHA-256 и запускаем установщик до показа главного экрана.
    /// Отказ или ошибка запоминаются на сеанс: ту же версию повторно не ставим.
    /// </summary>
    private async Task RunStartupGate()
    {
        if (_gateStarted) return;
        _gateStarted = true;
        try
        {
            Updater.AfterStart();
            if (UiPreview || AppInstance.Forbid("проверка при запуске") || !_allowShow) return;
            _splash.SetStatus("Проверяю обновления…");
            var m = await Updater.Check(Updater.GateBudget);
            if (m == null) { _gateOffline = Updater.LastError != null; return; }
            if (m.Version == Updater.DeclinedVersion) return;
            _updM = m;
            _splash.SetStatus($"Скачиваю обновление {m.Version}…", 0);
            var err = await Updater.Download(m, p => Ui(() => _splash.SetStatus($"Скачиваю обновление {m.Version}… {p}%", p)));
            if (err != null)
            {
                Updater.Decline(m.Version);
                _splash.SetStatus(err);
                await Task.Delay(2500);
                return;
            }

            // пакет скачан и проверен; туннель уже включён (редко: подключились раньше) — предупреждаем, пока не остановили
            if (Core.Running &&
                MessageBox.Show(this, "VPN сейчас включён. Для установки обновления он будет остановлен и включится снова после установки.\n\nУстановить сейчас?",
                    "Siberia Connect", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                Updater.Decline(m.Version);
                return;
            }
            _splash.SetStatus($"Устанавливаю обновление {m.Version}…", 100);
            var started = Updater.Start(m, reconnect: Core.Running || _pendingConnect || _startedAutostart, autostart: _startedAutostart);
            if (started != null)
            {
                Updater.Decline(m.Version);
                _splash.SetStatus(started);
                await Task.Delay(2500);
                return;
            }
            _exiting = true;
            ExitApp();    // установщик закроет остатки, заменит файлы и сам откроет новую версию один раз
        }
        catch (Exception ex) { Log.Write("startup update: " + ex.Message); }
        finally
        {
            _gateDone = true;
            if (!_exiting)
            {
                _splash.SetStatus("Запуск клиента…");
                if (_hideWhenGateDone) HideSplash();
                if (_pendingConnect) { _pendingConnect = false; _ = Task.Run(Core.Connect); }
            }
        }
    }

    private void FitToScreen()
    {
        try
        {
            var wa = Screen.FromControl(this).WorkingArea;
            int availableWidth = Math.Max(1, wa.Width - 40);
            int availableHeight = Math.Max(1, wa.Height - 40);
            MinimumSize = new Size(
                Math.Min(MinimumSize.Width, availableWidth),
                Math.Min(MinimumSize.Height, availableHeight));
            int w = Math.Min(Width, availableWidth), h = Math.Min(Height, availableHeight);
            if (w != Width || h != Height)
            {
                Size = new Size(w, h);
                Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
            }
        }
        catch { }
    }

    public void ShowFromTray()
    {
        _allowShow = true;
        Show();
        // 1.10.49: версия уже найдена, пока окно было свёрнуто — сразу предлагаем обновиться
        if (_updM != null) Emit(new JsonObject { ["type"] = "update", ["stage"] = "available", ["version"] = _updM.Version });
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        FitToScreen();
        Activate();
        BringToFront();
        StartWeb();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_exiting)
        {
            e.Cancel = true;
            Hide();   // 1.4.0: молча в трей, без всплывающих подсказок
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _nodeLatencyTimer.Dispose();
        Core.Shutdown();
        _tray.Visible = false;
        base.OnFormClosed(e);
    }

    private void ExitApp()
    {
        _exiting = true;
        Core.Shutdown();
        _tray.Visible = false;
        Log.Write("Exit");
        Application.Exit();
    }

    private void Ui(Action a)
    {
        try
        {
            if (!IsHandleCreated || IsDisposed) return;
            if (InvokeRequired) BeginInvoke(a); else a();
        }
        catch { }
    }

    // ───────────────────────── Трей ─────────────────────────

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть Siberia Connect", null, (_, _) => ShowFromTray());
        _miToggle = new ToolStripMenuItem("Подключить VPN", null, (_, _) => Task.Run(() =>
        {
            if (Core.Running) Core.UserDisconnect(); else Core.Connect();
        }));
        menu.Items.Add(_miToggle);
        // 1.3.0: связка с Telegram (только для аккаунтов без Telegram)
        var miLink = new ToolStripMenuItem("🔗 Связать с Telegram…", null, (_, _) => LinkTelegram()) { Visible = false };
        menu.Items.Add(miLink);
        menu.Opening += (_, _) => miLink.Visible = Core.Account?["app_only"]?.GetValue<bool>() == true;
        // 1.2.0: автовыбор сервера
        var miAuto = new ToolStripMenuItem("⚡️ Северное Сияние — автовыбор сервера") { CheckOnClick = false };
        miAuto.Click += (_, _) =>
        {
            var on = !Core.State.AutoSelect;
            Task.Run(() => { SetAutoMode(on); Ui(PushSnapshot); });
        };
        menu.Items.Add(miAuto);
        menu.Opening += (_, _) =>
        {
            miAuto.Checked = Core.State.AutoSelect;
            miAuto.Enabled = Core.State.Servers.Count > 1 && !Core.Busy;
        };
        menu.Items.Add(new ToolStripSeparator());

        // 1.1.0: оформление окна (только Windows 11 22H2+)
        var fx = new ToolStripMenuItem("Оформление окна") { Visible = false };   // 1.4.0: у бесрамочного окна стекла нет
        foreach (var (id, title) in new[]
                 {
                     (WindowFx.Mica, "Mica — матовое стекло"),
                     (WindowFx.Acrylic, "Acrylic — прозрачное стекло"),
                     (WindowFx.Off, "Без эффекта")
                 })
        {
            var item = new ToolStripMenuItem(title) { Tag = id };
            item.Click += (_, _) => SetBackdrop(id);
            fx.DropDownItems.Add(item);
        }
        fx.DropDownOpening += (_, _) =>
        {
            var cur = WindowFx.Normalize(Core.State.Backdrop);
            foreach (ToolStripItem i in fx.DropDownItems)
                if (i is ToolStripMenuItem m) m.Checked = (string)m.Tag == cur;
        };
        menu.Items.Add(fx);

        // 1.1.0: зашифрованная резервная копия настроек
        var bk = new ToolStripMenuItem("Резервная копия");
        bk.DropDownItems.Add("Сохранить копию настроек…", null, (_, _) => BackupSave());
        bk.DropDownItems.Add("Восстановить из копии…", null, (_, _) => BackupRestore());
        menu.Items.Add(bk);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());
        menu.Opening += (_, _) =>
        {
            _miToggle.Text = Core.Running ? "Отключить VPN" : "Подключить VPN";
            _miToggle.Enabled = (Core.HasSub || !string.IsNullOrEmpty(Core.State.AuthToken)) && !Core.Busy;
        };
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
        UpdateTray();
        _tray.Visible = true;
    }

    private void UpdateTray()
    {
        _tray.Icon = Core.Running ? _iconOn : _iconOff;
        _tray.Text = Core.Running ? "Siberia Connect — защищено" : "Siberia Connect — VPN выключен";
    }

    // ───────────────────────── WebView2 ─────────────────────────

    private async void StartWeb()
    {
        if (_webStarted) return;
        _webStarted = true;
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Paths.WebData);
            Log.Write("web: env ok");
            await _web.EnsureCoreWebView2Async(env);
            Log.Write("web: core ok");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            HideSplash();
            Log.Write("WebView2 runtime not found");
            if (MessageBox.Show(this,
                    "Для работы Siberia Connect нужен компонент Microsoft Edge WebView2.\n\nОткрыть страницу загрузки?",
                    "Siberia Connect", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
            return;
        }
        catch (Exception ex)
        {
            HideSplash();
            Log.Write("WebView2 init: " + ex);
            MessageBox.Show(this, "Не удалось запустить интерфейс: " + ex.Message, "Siberia Connect",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 1.3.0: первый запуск без ключа — аккаунт создаётся сам, кабинет откроется уже с входом
        if (Core.NeedsAutoRegister)
        {
            try { await Task.Run(Core.AutoRegister); } catch (Exception ex) { Log.Write("auth: " + ex.Message); }
        }

        var cw = _web.CoreWebView2;
        WolfAssets.Attach(cw);
        var s = cw.Settings;
        s.UserAgent = s.UserAgent + $" SiberiaConnectApp/{AppInfo.Version} SiberiaConnectWin/{AppInfo.Version}";
        s.AreDefaultContextMenusEnabled = false;
        s.AreDevToolsEnabled = Environment.GetCommandLineArgs().Contains("--devtools");
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;

        _bridgeId = await cw.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript());
        Log.Write("web: bridge ok");
        cw.WebMessageReceived += OnWebMessage;
        cw.NavigationStarting += OnNavigationStarting;
        cw.NavigationCompleted += OnNavigationCompleted;
        cw.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
        cw.ProcessFailed += (_, e) =>
        {
            Log.Write("WebView process failed: " + e.ProcessFailedKind);
            try { cw.Reload(); } catch { }
        };
        _ready = true;
        var dl = DeepLink.Take();
        Log.Write("web: navigate " + Home);
        cw.Navigate(dl != null ? Home + "&dl=" + dl : Home);
    }

    private string BridgeScript()
    {
        var init = Snapshot();
        init["version"] = AppInfo.Version;
        init["deviceId"] = Core.DeviceId;
        return AppInfo.ResourceText("Bridge.js").Replace("__INIT__", init.ToJsonString()) + "\n" + AppInfo.ResourceText("Compact.js");
    }

    private static bool IsOurs(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps &&
        u.Host.Equals(Host, StringComparison.OrdinalIgnoreCase);

    private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = e.Uri ?? "";
        Log.Write("nav starting: " + uri);
        if (AppInstance.Active && IsOurs(uri))
        {
            // режим экземпляра: боевой кабинет не открываем (страница сама ходит на сервер и может завести устройство) — показываем офлайн-страницу
            e.Cancel = true;
            AppInstance.DenyRemote("страница кабинета", Host);
            BeginInvoke(new Action(() =>
            {
                try { _web.CoreWebView2.NavigateToString(AppInfo.ResourceText("Offline.html").Replace("__HOME__", "about:blank")); } catch { }
            }));
            return;
        }
        if (IsOurs(uri) || uri.StartsWith("data:") || uri.StartsWith("about:")) return;
        e.Cancel = true;
        OpenExternal(uri);
    }

    private void HideSplash(bool force = false)
    {
        // заставка остаётся, пока идёт проверка обновления при запуске
        if (!force && _gateStarted && !_gateDone) { _hideWhenGateDone = true; return; }
        if (_web != null && !_web.Visible) _web.Visible = true;   // показываем WebView только когда новый UI готов
        if (_splash != null && _splash.Visible) { _splash.Visible = false; _web.Focus(); }
    }

    private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        Log.Write($"nav completed: ok={e.IsSuccess} err={e.WebErrorStatus}");
        Log.Write($"window: client={ClientSize.Width}x{ClientSize.Height} web={_web.Width}x{_web.Height} dpi={DeviceDpi} form={Width}x{Height}");
        if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            HideSplash(true);
            Log.Write("page load failed: " + e.WebErrorStatus);
            try
            {
                _web.CoreWebView2.NavigateToString(AppInfo.ResourceText("Offline.html").Replace("__HOME__", Home));
            }
            catch { }
            return;
        }
        // 1.10.21: заставка уходит только когда Compact.js закончил сборку нового UI (сигнал uiReady),
        // чтобы старый кабинет не мелькал между загрузкой страницы и применением нового дизайна.
        PushSnapshot();
        if (e.IsSuccess) QueueNodeLatency();
    }

    private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsOurs(e.Source)) return;
        string raw;
        try { raw = e.TryGetWebMessageAsString(); } catch { return; }
        JsonNode msg;
        try { msg = JsonNode.Parse(raw); } catch { return; }
        var cmd = msg?["cmd"]?.GetValue<string>() ?? "";
        var args = msg?["args"] as JsonArray;
        string A(int i)
        {
            if (args == null || args.Count <= i || args[i] == null) return "";
            return args[i] is JsonValue v && v.TryGetValue<string>(out var str) ? str : args[i].ToJsonString();
        }

        switch (cmd)
        {
            case "uiError":
                Log.Write("ui: " + A(0));
                break;
            case "uiReady":
                Log.Write("ui: ready " + A(0));
                HideSplash(true);
                break;
            case "setSub":
            {
                var url = A(0);
                Task.Run(() =>
                {
                    var r = Core.UpdateSub(url);
                    Ui(() => { PushSnapshot(); Emit(r); });
                });
                break;
            }
            case "connect":
                if (Core.State.TunMode && !Elevation.IsAdmin)
                {
                    if (Elevation.Relaunch("--connect")) { ExitApp(); return; }
                    Emit(new JsonObject { ["type"] = "state", ["state"] = "error",
                        ["error"] = "Для режима «Весь компьютер» нужно разрешение Windows. Нажми «Да» в окне или выключи режим в Профиле" });
                    break;
                }
                Task.Run(Core.Connect);
                break;
            case "tunMode":
            {
                var on = A(0) == "true";
                var wasRunning = Core.Running;
                Core.State.TunMode = on;
                Core.State.Save();
                if (on && !Elevation.IsAdmin)
                {
                    if (Elevation.Relaunch(wasRunning ? "--connect" : "")) { ExitApp(); return; }
                    Core.State.TunMode = false;
                    Core.State.Save();
                    Emit(new JsonObject { ["type"] = "toast", ["text"] = "Без разрешения Windows режим «Весь компьютер» не включить" });
                    PushSnapshot();
                    break;
                }
                if (Elevation.IsAdmin) AutoStart.Set(Core.State.AutoStart, on);
                PushSnapshot();
                Emit(new JsonObject { ["type"] = "toast", ["text"] = on ? "✅ Весь компьютер идёт через VPN" : "Режим «Весь компьютер» выключен" });
                if (wasRunning) Task.Run(Core.Reconnect);
                break;
            }
            case "disconnect":
                Task.Run(Core.UserDisconnect);
                break;
            case "select":
            {
                var g = A(0);
                Task.Run(() => { Core.Select(g); Ui(PushSnapshot); });
                break;
            }
            case "pingAll":
                QueueNodeLatency();
                break;
            case "open":
                OpenExternal(A(0));
                break;
            case "autoStart":
            {
                var on = A(0) == "true";
                AutoStart.Set(on, Core.State.TunMode);
                Core.State.AutoStart = on;
                Core.State.Save();
                PushSnapshot();
                break;
            }
            case "setSplit":     // 1.7.0: сплит-туннель — режим, домены, приложения
            {
                Core.State.SplitOnly = A(0) == "only";
                Core.State.SplitDomains = SplitList(A(1));
                Core.State.SplitApps = SplitList(A(2)).Select(Split.CleanApp).Where(x => x.Length > 0).Distinct().ToList();
                Core.State.SplitDomains = (Core.State.SplitDomains ?? new List<string>()).Select(Split.CleanDomain).Where(x => x.Length > 0).Distinct().ToList();
                Core.State.Save();
                PushSnapshot();
                var n = Core.State.SplitDomains.Count + Core.State.SplitApps.Count;
                Emit(new JsonObject { ["type"] = "toast", ["text"] = n == 0 ? "Исключения очищены" : "Исключения сохранены" });
                if (Core.Running) Task.Run(Core.Reconnect);
                break;
            }
            case "setDns":       // 1.7.0: DNS в режиме «Весь компьютер»
            {
                var d = A(0);
                Core.State.Dns = d is "google" or "adguard" or "quad9" ? d : "cf";
                Core.State.Save();
                PushSnapshot();
                if (Core.Running && Core.State.TunMode) Task.Run(Core.Reconnect);
                break;
            }
            case "setQuic":      // 1.7.0: отклонять QUIC (UDP 443)
            {
                Core.State.BlockQuic = A(0) == "true";
                Core.State.Save();
                PushSnapshot();
                if (Core.Running) Task.Run(Core.Reconnect);
                break;
            }
            case "appsList":     // 1.7.0: список программ для сплит-туннеля
                Task.Run(() =>
                {
                    JsonArray list;
                    try { list = AppChoices(); } catch { list = new JsonArray(); }
                    Ui(() => Emit(new JsonObject { ["type"] = "apps", ["list"] = list }));
                });
                break;
            case "advanced":
                try
                {
                    // 1.3.2: журнал одним архивом на рабочем столе — его достаточно отправить в поддержку (ключей в нём нет)
                    var zip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SiberiaConnect-logs.zip");
                    if (File.Exists(zip)) File.Delete(zip);
                    using (var za = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
                        foreach (var f in Directory.GetFiles(Paths.Logs))
                        {
                            using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var dst = za.CreateEntry(Path.GetFileName(f)).Open();
                            src.CopyTo(dst);
                        }
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true });
                    Emit(new JsonObject { ["type"] = "toast", ["text"] = "Журнал сохранён на рабочий стол: SiberiaConnect-logs.zip — отправь его в поддержку" });
                }
                catch { try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Paths.Logs}\"") { UseShellExecute = true }); } catch { } }
                break;
            case "installUpdate":
                StartInstall();
                break;
            case "checkUpdate":     // 1.4.0: кнопка «Проверить обновления»
                _ = CheckUpdate(true);
                break;
            case "autoUpdate":      // 1.4.0: галочка «Автообновление»
            {
                var on = A(0) == "true";
                Core.State.AutoUpdate = on;
                Core.State.Save();
                PushSnapshot();
                if (on && _updM != null) _ = AutoFlow(_updM);
                break;
            }
            case "authToken":       // 1.3.0: кабинет вошёл/вышел (1.5.0: выход — полный, через OnLoggedOut)
            {
                var t = A(0);
                Task.Run(() => { Core.AdoptToken(t); Ui(() => { _ = RefreshBridge(); PushSnapshot(); }); });
                break;
            }
            case "redeem":          // 1.5.0: умный ввод
            {
                var text = A(0);
                Task.Run(() => Core.Redeem(text, ev => Ui(() => Emit(ev))));
                break;
            }
            case "rebind":          // 1.6.0: «Перенести ключ на этот ПК» → /v1/rebind, затем сразу подключаемся
                Task.Run(() =>
                {
                    var ok = Core.Rebind(ev => Ui(() => Emit(ev)));
                    Ui(() =>
                    {
                        _ = RefreshBridge();
                        PushSnapshot();
                        if (!ok) return;
                        if (Core.State.TunMode && !Elevation.IsAdmin)
                        {
                            if (Elevation.Relaunch("--connect")) { ExitApp(); return; }
                            Emit(new JsonObject { ["type"] = "state", ["state"] = "error",
                                ["error"] = "Ключ перенесён. Для режима «Весь компьютер» нужно разрешение Windows — нажми на снежинку" });
                            return;
                        }
                        Task.Run(Core.Connect);
                    });
                });
                break;
            case "linkTelegram":    // 1.3.0
                BeginInvoke(new Action(LinkTelegram));
                break;
            case "autoMode":        // 1.2.0
            {
                var on = A(0) == "true";
                Task.Run(() => { SetAutoMode(on); Ui(PushSnapshot); });
                break;
            }
            case "backdrop":        // 1.1.0
                SetBackdrop(A(0));
                break;
            case "backupSave":      // 1.1.0
                BeginInvoke(new Action(BackupSave));
                break;
            case "backupRestore":   // 1.1.0
                BeginInvoke(new Action(BackupRestore));
                break;
            case "drag":            // 1.4.0: перетаскивание окна за верхнюю полосу страницы
                ReleaseCapture();
                SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);   // WM_NCLBUTTONDOWN, HTCAPTION
                break;
            case "hide":            // 1.4.0: кнопка × — молча в трей
                Hide();
                break;
            case "reload":
                try { _web.CoreWebView2.Navigate(Home); } catch { }
                break;
        }
    }

    // ───────────────────────── 1.4.0: тихое автообновление ─────────────────────────

    // Локальный просмотр интерфейса без установки пакета поверх тестовой сборки.
    private static readonly bool UiPreview = Environment.GetCommandLineArgs().Contains("--ui-preview");
    private Updater.Manifest _updM;
    private int _updBusy;
    private System.Threading.Timer _updTimer;

    /// <summary>Проверка win.json в фоне: через 20 секунд после старта и затем раз в 6 часов (запуск окна не задерживается).</summary>
    private void StartUpdateTimer()
    {
        if (UiPreview || AppInstance.Forbid("таймер обновлений")) return;
        _updTimer = new System.Threading.Timer(_ => { _ = CheckUpdate(false); }, null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(10));
    }

    private async Task CheckUpdate(bool manual)
    {
        if (UiPreview || AppInstance.Forbid("проверка обновлений")) return;
        if (Interlocked.Exchange(ref _updBusy, 1) == 1) { if (manual) Ui(() => Emit(new JsonObject { ["type"] = "update", ["stage"] = "checking" })); return; }
        if (manual) Ui(() => Emit(new JsonObject { ["type"] = "update", ["stage"] = "checking" }));
        try
        {
            var minimum = await Updater.FetchMinimum();
            var forced = !string.IsNullOrEmpty(minimum) && Updater.Cmp(AppInfo.Version, minimum) < 0;
            var m = await Updater.Check();
            _updM = m;
            if (m == null)
            {
                Ui(() =>
                {
                    PushSnapshot();
                    if (manual) Emit(new JsonObject { ["type"] = "update", ["stage"] = Updater.LastError != null ? "error" : "none", ["text"] = Updater.LastError ?? "" });
                });
                return;
            }
            Log.Write($"update: на сервере {m.Version}, у нас {AppInfo.Version}");
            Ui(() =>
            {
                PushSnapshot();
                Emit(new JsonObject { ["type"] = "update", ["stage"] = "available", ["version"] = m.Version });
            });
            if (forced)
            {
                Log.Write($"update: версия {AppInfo.Version} ниже обязательной {minimum}");
                Ui(() => Emit(new JsonObject { ["type"] = "update", ["stage"] = "required", ["version"] = m.Version, ["minimum"] = minimum }));
                await AutoFlow(m);
            }
            else if (Core.State.AutoUpdate)
            {
                // VPN включён и окно открыто — ждём нажатия «Обновить» в блокирующем окне
                if (!(Core.Running && Visible)) await AutoFlow(m);
            }
        }
        catch (Exception ex) { Log.Write("update check: " + ex.Message); }
        finally { Interlocked.Exchange(ref _updBusy, 0); }
    }

    /// <summary>Автообновление: скачать и проверить заранее. Окно в трее — ставим сразу, открыто — предлагаем «Перезапустить».</summary>
    private async Task AutoFlow(Updater.Manifest m)
    {
        // отказ или ошибка в этом сеансе — повторно эту версию сами не качаем и не ставим
        if (m.Version == Updater.DeclinedVersion) return;
        var err = await Updater.Download(m, p => Ui(() =>
        {
            if (Visible) Emit(new JsonObject { ["type"] = "update", ["stage"] = "download", ["pct"] = p });
        }));
        if (err != null) { Log.Write("auto-update: " + err); Updater.Decline(m.Version); return; }
        Ui(() =>
        {
            Emit(new JsonObject { ["type"] = "update", ["stage"] = "ready", ["version"] = m.Version });
            if (Visible || Core.Busy) return;
            // окно свёрнуто в трей. Туннель включён — молча его не останавливаем: обновление поставится по кнопке или при следующем запуске
            if (Core.Running)
            {
                try { _tray.ShowBalloonTip(5000, "Siberia Connect", $"Доступно обновление {m.Version}. Установится при следующем запуске или по кнопке в приложении — VPN не прерываем.", ToolTipIcon.Info); } catch { }
                return;
            }
            StartInstall();   // установщик сам закроет приложение, поставит файлы и один раз запустит новую версию
        });
    }

    private void StartInstall()
    {
        if (UiPreview || AppInstance.Forbid("установка обновления")) return;
        var vpnOn = Core.Running;
        var reconnect = vpnOn || _startedAutostart;
        Task.Run(async () =>
        {
            var err = await Updater.Install(reconnect,
                p => Ui(() => Emit(new JsonObject { ["type"] = "update", ["stage"] = "download", ["pct"] = p })), _startedAutostart);
            Ui(() =>
            {
                if (err != null) { Emit(new JsonObject { ["type"] = "update", ["stage"] = "error", ["text"] = err }); return; }
                Emit(new JsonObject { ["type"] = "update", ["stage"] = "install" });
                ExitApp();   // установщик заменит файлы и сам запустит новую версию
            });
        });
    }

    private void OnCoreEvent(JsonObject ev)
    {
        if (ev["type"]?.GetValue<string>() == "account")   // 1.3.0: подписка кончилась — сразу к тарифам
        {
            if (ev["state"]?.GetValue<string>() == "expired" && Visible) Exec("try{go('plans')}catch(e){}");
            Emit(ev);
            return;
        }
        UpdateTray();
        _stats.Enabled = Core.Running;
        PushSnapshot();
        Emit(ev);
        // проверка при запуске не дотянулась до сервера обновлений: VPN мог быть нужен — как только он включён, проверяем ещё раз
        if (_gateOffline && Core.Running) { _gateOffline = false; _ = CheckUpdate(false); }
        var st = ev["state"]?.GetValue<string>();
        if (st == "error" && !Visible)
            _tray.ShowBalloonTip(4000, "Siberia Connect", ev["error"]?.GetValue<string>() ?? "Ошибка подключения", ToolTipIcon.Warning);
    }

    private JsonObject Snapshot()
    {
        var servers = new JsonArray();
        var auto = Core.State.AutoSelect && Core.State.Servers.Count > 1;
        // 1.2.0: «Северное Сияние (Авто)» — первым пунктом списка; кабинет показывает его как обычный сервер
        if (Core.State.Servers.Count > 1)
        {
            var active = Core.Running ? Core.State.Servers.FirstOrDefault(x => x.Guid == Core.ActiveGuid) : null;
            servers.Add(new JsonObject
            {
                ["guid"] = VpnCore.AutoGuid,
                ["name"] = auto && active != null ? $"⚡️ Северное Сияние → {active.Name}" : VpnCore.AutoName,
                ["selected"] = auto,
                ["auto"] = true
            });
        }
        foreach (var s in Core.State.Servers)
            servers.Add(new JsonObject
            {
                ["guid"] = s.Guid, ["name"] = s.Name,
                ["selected"] = !auto && s.Guid == Core.State.Selected,
                ["active"] = Core.Running && s.Guid == Core.ActiveGuid,
                ["ping"] = Core.NodeLatencyOf(s.Guid)
            });
        return new JsonObject
        {
            ["running"] = Core.Running,
            ["hasSub"] = Core.HasSub,
            ["subUrl"] = Core.State.SubUrl ?? "",
            ["servers"] = servers,
            ["autoStart"] = Core.State.AutoStart,
            ["tun"] = Core.State.TunMode,
            ["tunActive"] = Core.TunActive,
            ["auto"] = Core.State.AutoSelect,
            ["appToken"] = Core.State.AuthToken ?? "",
            ["deadTok"] = Core.State.DeadToken ?? "",
            ["account"] = Core.Account?["state"]?.GetValue<string>() ?? "",
            ["lock"] = Core.LockSnapshot(),      // 1.6.0: ключ привязан к другому устройству (null — нет)
            ["activeGuid"] = Core.Running ? Core.ActiveGuid : "",
            ["admin"] = Elevation.IsAdmin,
            ["glass"] = _glass,
            ["backdrop"] = WindowFx.Normalize(Core.State.Backdrop),
            ["backdropSupported"] = WindowFx.Supported,
            ["update"] = _updM?.Version ?? "",
            ["autoUpdate"] = Core.State.AutoUpdate,
            ["split"] = new JsonObject
            {
                ["only"] = Core.State.SplitOnly,
                ["domains"] = new JsonArray((Core.State.SplitDomains ?? new List<string>()).Select(d => (JsonNode)JsonValue.Create(d)).ToArray()),
                ["apps"] = new JsonArray((Core.State.SplitApps ?? new List<string>()).Select(a => (JsonNode)JsonValue.Create(a)).ToArray())
            },
            ["dns"] = Core.State.Dns,
            ["quic"] = Core.State.BlockQuic,
            ["stats"] = StatsJson()
        };
    }

    private JsonObject StatsJson()
    {
        var (rx, tx) = VpnCore.Traffic();
        return new JsonObject
        {
            ["rx"] = rx, ["tx"] = tx, ["since"] = Core.Since,
            ["now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    private void PushSnapshot() => Exec("window.__scSnap&&window.__scSnap(" + Snapshot().ToJsonString() + ")");

    private void QueueNodeLatency()
    {
        if (!_ready || !Visible || _exiting || !Core.HasSub) return;
        if (Interlocked.Exchange(ref _nodeLatencyQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await Core.RefreshNodeLatency()) Ui(PushSnapshot);
            }
            catch (Exception ex) { Log.Write("node latency: " + ex.GetType().Name); }
            finally { Interlocked.Exchange(ref _nodeLatencyQueued, 0); }
        });
    }

    private void PushStats()
    {
        if (!Visible) return;
        Exec("window.__scSnap&&window.__scSnap(" + new JsonObject { ["stats"] = StatsJson() }.ToJsonString() + ")");
    }

    private void Emit(JsonObject ev) => Exec("window.scNative&&window.scNative(" + ev.ToJsonString() + ")");

    private void Exec(string js)
    {
        if (!_ready || _web.CoreWebView2 == null) return;
        try { _ = _web.CoreWebView2.ExecuteScriptAsync(js); } catch { }
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(
        uint flags, uint query, string association, string verb, IntPtr output, ref uint length);

    private static bool TryOpenTelegramLogin(Uri webLink)
    {
        if (webLink.Scheme != Uri.UriSchemeHttps || !webLink.IsDefaultPort || webLink.UserInfo.Length != 0
            || !webLink.Host.Equals("t.me", StringComparison.OrdinalIgnoreCase)
            || !webLink.AbsolutePath.TrimEnd('/').Equals("/SibirConnectBot", StringComparison.OrdinalIgnoreCase))
            return false;

        // Передаём тот же одноразовый код входа, который выдал сайт.
        const string startPrefix = "?start=";
        if (!webLink.Query.StartsWith(startPrefix, StringComparison.Ordinal)) return false;
        var token = webLink.Query[startPrefix.Length..];
        if (!System.Text.RegularExpressions.Regex.IsMatch(token, @"\A[A-Za-z0-9_-]{1,64}\z")) return false;

        const uint assocIsProtocol = 0x00001000;
        const uint assocCommand = 1;
        const int requiredBufferReported = 1; // S_FALSE для запроса без буфера.
        uint length = 0;
        if (AssocQueryString(assocIsProtocol, assocCommand, "tg", "open", IntPtr.Zero, ref length)
            != requiredBufferReported || length < 2)
            return false;

        try
        {
            Process.Start(new ProcessStartInfo($"tg://resolve?domain=SibirConnectBot&start={token}")
            {
                UseShellExecute = true,
                ErrorDialog = false
            });
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static List<string> SplitList(string json)
    {
        var res = new List<string>();
        try
        {
            var arr = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json) as JsonArray;
            if (arr == null) return res;
            foreach (var n in arr)
            {
                var s = n?.ToString();
                if (!string.IsNullOrWhiteSpace(s)) res.Add(s.Trim());
            }
        }
        catch { }
        return res;
    }

    /// <summary>1.7.0: программы для сплит-туннеля — запущенные сейчас и зарегистрированные в App Paths.</summary>
    private static JsonArray AppChoices()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var exe = p.ProcessName + ".exe";
                    if (exe.Length < 5 || map.ContainsKey(exe)) continue;
                    var title = p.MainModule?.FileVersionInfo?.FileDescription;
                    map[exe] = string.IsNullOrWhiteSpace(title) ? p.ProcessName : title;
                }
                catch { }
            }
        }
        catch { }
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (k == null) continue;
                foreach (var sub in k.GetSubKeyNames())
                {
                    try
                    {
                        using var sk = k.OpenSubKey(sub);
                        var path = (sk?.GetValue(null) as string ?? "").Trim('"');
                        var exe = Path.GetFileName(path);
                        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = sub;
                        if (exe.Length < 5) continue;
                        if (!map.ContainsKey(exe)) map[exe] = Path.GetFileNameWithoutExtension(exe);
                    }
                    catch { }
                }
            }
            catch { }
        }
        var arr = new JsonArray();
        foreach (var kv in map.OrderBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase).Take(120))
            arr.Add(new JsonObject { ["exe"] = kv.Key.ToLowerInvariant(), ["name"] = kv.Value });
        return arr;
    }

    private static void OpenExternal(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp && u.Scheme != "tg") return;
        if (TryOpenTelegramLogin(u)) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("open: " + ex.Message); }
    }
}
