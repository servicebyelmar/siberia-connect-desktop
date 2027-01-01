/* Siberia Connect для Windows: мост между кабинетом и VPN-движком приложения */
(function () {
  if (window.SCNative) return;
  var S = __INIT__;
  function send(cmd, args) {
    try { window.chrome.webview.postMessage(JSON.stringify({ cmd: cmd, args: args || [] })); } catch (e) {}
  }
  /* 1.1.0: стекло Windows 11. Страница получает html.sc-glass и data-sc-backdrop="mica|acrylic|off";
     фон делаем прозрачным с фирменным синим оттенком — под ним Mica/Acrylic окна. */
  var GLASS_CSS = 'html.sc-glass{background:transparent!important}' +
    'html.sc-glass body{background:rgba(6,15,42,var(--sc-glass-tint,.62))!important}' +
    'html.sc-glass[data-sc-backdrop="acrylic"] body{--sc-glass-tint:.5}';
  function glass() {
    try {
      var d = document.documentElement;
      if (!d) return;
      if (!document.getElementById('sc-glass-css')) {
        var st = document.createElement('style');
        st.id = 'sc-glass-css';
        st.textContent = GLASS_CSS;
        (document.head || d).appendChild(st);
      }
      d.classList.toggle('sc-glass', !!S.glass);
      d.setAttribute('data-sc-backdrop', S.glass ? (S.backdrop || 'mica') : 'off');
    } catch (e) {}
  }
  glass();
  document.addEventListener('DOMContentLoaded', glass);

  /* 1.3.0: один вход на приложение и кабинет (localStorage 'sc_tok').
     1.5.0: источник истины — приложение (S — свежий снимок: скрипт перерегистрируется при каждой смене входа).
     У приложения есть вход — кабинет получает именно его (старый токен страницы не может «вернуть» отозванный вход);
     отозванный токен (deadTok) убираем; входа у приложения нет, а кабинет вошёл сам — сообщаем приложению. */
  try {
    var _si = Storage.prototype.setItem, _ri = Storage.prototype.removeItem;
    var cur = localStorage.getItem('sc_tok') || '';
    if (cur && S.deadTok && cur === S.deadTok) { _ri.call(localStorage, 'sc_tok'); cur = ''; }
    if (S.appToken && cur !== S.appToken) _si.call(localStorage, 'sc_tok', S.appToken);
    else if (!S.appToken && cur) { S.appToken = cur; send('authToken', [cur]); }
    Storage.prototype.setItem = function (k, v) {
      var r = _si.apply(this, arguments);
      try { if (this === window.localStorage && k === 'sc_tok' && String(v) !== S.appToken) { S.appToken = String(v); send('authToken', [String(v)]); } } catch (e) {}
      return r;
    };
    Storage.prototype.removeItem = function (k) {
      var r = _ri.apply(this, arguments);
      try { if (this === window.localStorage && k === 'sc_tok' && S.appToken) { S.appToken = ''; send('authToken', ['']); } } catch (e) {}
      return r;
    };
  } catch (e) {}
  window.__scSnap = function (s) { if (!s) return; for (var k in s) S[k] = s[k]; if ('glass' in s) glass(); };
  window.SCNative = {
    platform: 'windows',
    version: function () { return S.version || ''; },
    deviceId: function () { return S.deviceId || ''; },
    isRunning: function () { return !!S.running; },
    hasSub: function () { return !!S.hasSub; },
    subUrl: function () { return S.subUrl || ''; },
    setSub: function (u) { send('setSub', [String(u || '')]); },
    connect: function () { send('connect'); },
    disconnect: function () { send('disconnect'); },
    servers: function () { return JSON.stringify(S.servers || []); },
    select: function (g) { (S.servers || []).forEach(function (x) { x.selected = x.guid === g; }); send('select', [String(g)]); },
    openExternal: function (u) { send('open', [String(u || '')]); },
    stats: function () { var s = S.stats || {}; return JSON.stringify({ rx: s.rx || 0, tx: s.tx || 0, since: s.since || 0, now: s.now || Date.now() }); },
    autoStart: function () { return !!S.autoStart; },
    tunMode: function () { return !!S.tun; },
    tunActive: function () { return !!S.tunActive; },
    setTunMode: function (on) { S.tun = !!on; send('tunMode', [!!on]); },
    setAutoStart: function (on) { S.autoStart = !!on; send('autoStart', [!!on]); },
    advanced: function () { send('advanced'); },
    installUpdate: function () { send('installUpdate'); },
    /* 1.4.0: тихое автообновление */
    updateVersion: function () { return S.update || ''; },          // версия, доступная на сервере (подпись уже проверена); '' — обновлений нет
    autoUpdate: function () { return S.autoUpdate !== false; },
    setAutoUpdate: function (on) { S.autoUpdate = !!on; send('autoUpdate', [!!on]); },
    checkUpdate: function () { send('checkUpdate'); },
    /* 1.3.0 */
    account: function () { return S.account || ''; },               // active | expired | blocked | device_limit | ''
    linkTelegram: function () { send('linkTelegram'); },
    /* 1.6.0: ключ привязан к другому устройству (ACTIVATION_V2). lock() — JSON {code, deviceName, canRebind, retryAfter, rebindAt, message} или '';
       rebind() — «Перенести ключ на этот ПК»: POST /v1/rebind, затем подключение. События: {type:'account', state:'device_locked', …}
       и {type:'rebind', stage:'busy|ok|error', message} */
    lock: function () { return S.lock ? JSON.stringify(S.lock) : ''; },
    rebind: function () { send('rebind'); },
    /* 1.5.0: одно поле — ключ vless://, ссылка подписки, код VPN-XXXX-XXXX, SC-XXXXX-XXXXX или номер подписки.
       Ответ — событие {type:'redeem', stage:'busy|wait_tg|ok|error', message} */
    redeem: function (text) { send('redeem', [String(text || '')]); },
    loggedIn: function () { return !!S.appToken; },
    /* Локальные ассеты волка вшиты в exe и отдаются без сети через sc-assets.local. */
    assetBase: function () { return 'https://sc-assets.local/'; },
    wolfMediaVersion: function () { return 1; },
    /* 1.2.0: «Северное Сияние (Авто)». В servers() первым идёт {guid:'auto', auto:true};
       у серверов есть ping (мс, -1 — нет связи, 0 — не проверяли) и active (через него подключены сейчас) */
    autoMode: function () { return !!S.auto; },
    setAutoMode: function (on) { S.auto = !!on; send('autoMode', [!!on]); },
    activeServer: function () { return S.activeGuid || ''; },
    pingAll: function () { send('pingAll'); },
    /* 1.1.0 */
    backdrop: function () { return S.backdrop || 'mica'; },          // mica | acrylic | off
    backdropSupported: function () { return !!S.backdropSupported; },
    glass: function () { return !!S.glass; },
    setBackdrop: function (m) { S.backdrop = String(m || 'mica'); send('backdrop', [S.backdrop]); },
    backupSave: function () { send('backupSave'); },
    backupRestore: function () { send('backupRestore'); },
    /* 1.7.0: сплит-туннель, DNS в туннеле и блокировка QUIC */
    split: function () { var s = S.split || {}; return JSON.stringify({ only: !!s.only, domains: s.domains || [], apps: s.apps || [] }); },
    setSplit: function (only, domains, apps) {
      S.split = { only: !!only, domains: domains || [], apps: apps || [] };
      send('setSplit', [only ? 'only' : 'bypass', JSON.stringify(domains || []), JSON.stringify(apps || [])]);
    },
    dns: function () { return S.dns || 'cf'; },
    setDns: function (k) { S.dns = String(k || 'cf'); send('setDns', [S.dns]); },
    quic: function () { return S.quic !== false; },
    setQuic: function (on) { S.quic = !!on; send('setQuic', [!!on]); },
    listApps: function () { send('appsList'); }
  };
})();
