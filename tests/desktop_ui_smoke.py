"""Offline desktop UI contract checks. Requires Playwright and Chromium (not WinForms/WebView2)."""
import json
import os
from pathlib import Path
from playwright.sync_api import sync_playwright

SRC = Path(__file__).resolve().parents[1] / "src"
stub = """
window.testMessages = [];
window.testToasts = [];
window.chrome = window.chrome || {};
window.chrome.webview = {postMessage: raw => window.testMessages.push(JSON.parse(raw))};
window.toast = t => window.testToasts.push(t);
window.H = v => String(v);
window.dword = () => 'дней';
window.showLogin = async function () {
  const b = document.createElement('button');
  b.id = 'lgbtn';
  b.onclick = () => window.SCNative.openExternal('https://t.me/SibirConnectBot?start=fake');
  document.body.appendChild(b);
};
"""
fixture = """<!doctype html><html class="win" lang="ru"><head>
<meta charset=utf-8><style>body{margin:0}*{box-sizing:border-box}</style></head>
<body><main class="wrap"><section class="on" id="s-profile"></section></main></body></html>"""


def run():
    initial = {"appToken": "", "deadTok": "old-test", "deviceId": "fake", "version": "test"}
    bridge = (SRC / "Bridge.js").read_text(encoding="utf-8").replace("__INIT__", json.dumps(initial))
    compact = (SRC / "Compact.js").read_text(encoding="utf-8")
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=os.getenv("SC_CHROMIUM") or None, headless=True)
        page = browser.new_page(viewport={"width": 430, "height": 820}, service_workers="block")
        page.clock.install()
        page.set_default_timeout(12000)
        errors = []
        page.on("pageerror", lambda exc: errors.append(str(exc)))
        page.route("**/*", lambda route: route.fulfill(status=200, content_type="text/html", body=fixture)
                   if route.request.resource_type == "document" else route.abort())
        page.add_init_script(script=stub + "\n" + bridge + "\n" + compact)
        page.goto("https://desktop.example.invalid/app/")
        page.locator("#sc-au-in").wait_for()
        assert page.locator("#sc-au-open").is_visible()
        assert page.locator("#sc-bot-theme").count() == 1
        page.locator("#sc-au-in").fill("\u200bSC-TEST-KEY  ")
        page.locator("#sc-au-go").click()
        assert page.evaluate("testMessages") == [{"cmd": "redeem", "args": ["SC-TEST-KEY"]}]
        assert page.locator("#sc-au-open").is_disabled()
        page.evaluate("scNative({type:'redeem', stage:'error', message:'Ошибка'})")
        assert "Ошибка" in page.locator("#sc-au-msg").inner_text()
        assert page.locator("#sc-au-open").is_enabled()
        page.locator("#sc-au-open").click()
        assert page.evaluate("testMessages.at(-1)") == {
            "cmd": "open", "args": ["https://t.me/SibirConnectBot?start=fake"]}
        page.evaluate("localStorage.setItem('sc_tok','test')")
        assert page.evaluate("testMessages.at(-1)") == {"cmd": "authToken", "args": ["test"]}
        page.evaluate("scNative({type:'redeem', stage:'ok'})")
        assert page.evaluate("testToasts") == []
        page.locator("#sc-auth").wait_for(state="hidden")

        # A same-size replacement must appear in the very next snapshot.
        page.evaluate("__scSnap({servers:[{guid:'fi'},{guid:'nl'}]})")
        page.evaluate("__scSnap({servers:[{guid:'fi'},{guid:'kz',name:'🇰🇿 Ирбис · Южный'}]})")
        assert page.evaluate("JSON.parse(SCNative.servers())[1].name") == "🇰🇿 Ирбис · Южный"
        page.evaluate("SCNative.select('kz'); SCNative.connect(); SCNative.disconnect()")
        assert page.evaluate("testMessages.slice(-3)") == [
            {"cmd": "select", "args": ["kz"]}, {"cmd": "connect", "args": []},
            {"cmd": "disconnect", "args": []}]
        for state, expected in {
            "active": "Доступ активен", "device_limit": "Лимит устройств",
            "error": "Не удалось проверить доступ", "blocked": "Приостановлен",
            "expired": "Доступ закончился", "none": "Без подписки",
        }.items():
            page.evaluate("""state => {
                window.D = {status:'active', state, devices:{registered:2,limit:2}, days_left:10,period:30};
                document.getElementById('s-profile').innerHTML = '<div class="nxp"></div>';
            }""", state)
            assert expected in page.locator(".scp-pill").inner_text(), state
            if state == "device_limit":
                assert page.locator(".scp-tile").first.get_attribute("onclick") == "nxDevices()"
        # A saved choice is not proof of an active system tunnel. Simulate a
        # rejected elevation request and a snapshot while settings stay open.
        page.evaluate("__scSnap({running:false,tun:false,tunActive:false,autoUpdate:true})")
        page.locator(".sc-nav [data-k=settings]").click()
        mode = page.locator("#sc-settings [onclick='scSetTun()']")
        mode.click()
        assert page.evaluate("testMessages.at(-1)") == {"cmd": "tunMode", "args": [True]}
        assert "при подключении — весь компьютер" in mode.inner_text()
        page.evaluate("__scSnap({running:true,tun:false,tunActive:false})")
        assert "работает системный прокси" in mode.inner_text()
        assert not mode.locator(".nxtg.on").count()
        page.evaluate("__scSnap({running:true,tun:true,tunActive:true})")
        assert "работает режим «Весь компьютер»" in mode.inner_text()
        page.locator("#sc-settings [onclick='scSetAu()']").click()
        assert page.evaluate("testMessages.at(-1)") == {"cmd": "autoUpdate", "args": [False]}
        check = page.locator("#sc-settings [onclick='scCheckUpd()']")
        check.click()
        assert page.evaluate("testMessages.at(-1)") == {"cmd": "checkUpdate", "args": []}
        page.evaluate("scNative({type:'update',stage:'checking'}); scCheckUpd()")
        assert page.evaluate("testMessages.filter(x=>x.cmd==='checkUpdate').length") == 1
        assert check.count() == 0
        page.evaluate("scNative({type:'update',stage:'none'})")
        page.clock.fast_forward(18000)
        assert "Установлена последняя версия" in check.inner_text()
        assert not any("последняя версия" in t for t in page.evaluate("testToasts"))
        check.click()
        page.evaluate("scNative({type:'update',stage:'error',text:'Нет связи'})")
        assert "Нет связи" in check.inner_text()
        check.click()
        # A dropped bridge message must not leave the settings row disabled forever.
        page.clock.fast_forward(18000)
        assert "Нет ответа от приложения" in check.inner_text()
        check.click()
        page.evaluate("__scSnap({update:'99.0.1'}); scNative({type:'update',stage:'available',version:'99.0.1'})")
        page.clock.fast_forward(18000)
        assert "Обновить до v99.0.1" in page.locator("#sc-settings [onclick='scUpdGo2()']").inner_text()
        assert not page.evaluate("testMessages.some(x=>x.cmd==='installUpdate')")
        page.evaluate("localStorage.removeItem('sc_tok')")
        assert page.evaluate("testMessages.at(-1)") == {"cmd": "authToken", "args": [""]}
        assert not errors, errors
        browser.close()
        print("PASS UI: key, Telegram, account states, snapshots, connect/disconnect, modes, updates, logout")


if __name__ == "__main__":
    run()
