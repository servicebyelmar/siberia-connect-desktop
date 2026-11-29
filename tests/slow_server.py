"""Локальный сервер обновлений для E2E: файлы отдаёт медленно, чтобы успеть нажать «Позже». python slow_server.py <каталог> <порт>"""
import http.server, os, sys, time

ROOT, PORT = sys.argv[1], int(sys.argv[2])


class H(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *a, **k):
        super().__init__(*a, directory=ROOT, **k)

    def copyfile(self, source, outputfile):
        while True:
            buf = source.read(65536)
            if not buf:
                break
            try:
                outputfile.write(buf)
                outputfile.flush()
            except Exception:
                return
            time.sleep(0.25)

    def log_message(self, *a):
        pass


http.server.ThreadingHTTPServer(("127.0.0.1", PORT), H).serve_forever()
