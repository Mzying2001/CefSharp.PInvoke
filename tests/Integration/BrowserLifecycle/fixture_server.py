"""Static fixture pages and loopback endpoints shared by the CEF verifiers."""

import argparse
import struct
import zlib
from functools import partial
from html import escape
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from threading import Event, Lock
from urllib.parse import urlsplit


class FixtureHandler(SimpleHTTPRequestHandler):
    downloads = {}
    image_requests = {}
    download_lock = Lock()

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        if self.path == "/upload" and 0 < length <= 1024:
            self.reply(self.headers.get("X-Multi", "") + ":" + self.rfile.read(length).decode("utf-8"))
            return
        if self.path != "/frame-post" or not 0 < length <= 1024:
            self.send_error(400)
            return
        self.reply(self.rfile.read(length).decode("utf-8"))

    def do_GET(self):
        target = urlsplit(self.path)
        path = target.path
        if path == "/basic-auth":
            if self.headers.get("Authorization") == "Basic dXNlcjpwYXNz":
                self.reply("authenticated")
            else:
                self.send_response(401)
                self.send_header("WWW-Authenticate", 'Basic realm="loopback"')
                self.send_header("Content-Length", "0")
                self.end_headers()
        elif path == "/settings-image":
            def chunk(tag, data):
                return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

            header = struct.pack(">IIBBBBB", 1200, 120, 8, 0, 0, 0, 0)
            body = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
                    + chunk(b"IDAT", zlib.compress(bytes(1201 * 120))) + chunk(b"IEND", b""))
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        elif path == "/settings-encoding":
            self.reply("<!doctype html><body>caf\u00e9</body>", "text/html")
        elif path == "/settings-font":
            self.reply('<!doctype html><meta charset="utf-8"><body style="font-family:Arial">'
                       '<div id="sample" style="width:10em">MMMM</div>'
                       '<div id="control" style="font-size:31px;width:10em">MMMM</div>', "text/html")
        elif path == "/settings-page":
            self.reply("<body>disabled<script>document.body.textContent='enabled'</script></body>", "text/html")
        elif path == "/frame-image":
            with self.download_lock:
                self.image_requests[target.query] = self.image_requests.get(target.query, 0) + 1
            self.reply('<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"/>', "image/svg+xml")
        elif path == "/frame-image-count":
            with self.download_lock:
                count = self.image_requests.pop(target.query, 0)
            self.reply(str(count))
        elif path == "/frame-delay":
            Event().wait(1 if target.query == "stop" else 0.1)
            self.reply("ready")
        elif path == "/request-cookie":
            self.send_response(200)
            self.send_header("Set-Cookie", "blocked=server; Path=/")
            body = self.headers.get("Cookie", "none").encode()
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        elif path == "/cookie":
            self.reply(self.headers.get("Cookie", ""))
        elif path == "/request-redirect":
            self.send_response(302)
            self.send_header("Location", "/request-original")
            self.send_header("Content-Length", "0")
            self.end_headers()
        elif path == "/request-final":
            self.reply("redirected")
        elif path == "/request-delayed":
            self.reply(self.headers.get("X-Fixture", "missing"))
        elif path == "/request-failure":
            self.close_connection = True
        elif path == "/request-chunks":
            self.reply("abc" * 65536)
        elif path == "/request-filter":
            self.reply("filter body")
        elif path in ("/request-original", "/request-cancel"):
            self.reply("unexpected")
        elif path == "/download":
            self.download(target.query)
        elif path == "/download-link":
            color = "#45ac31" if target.query.endswith("-deny") else "#805eac"
            self.reply(f'<a download style="display:block;width:64px;height:64px;background:{color};color:transparent" href="/download?' +
                       escape(target.query, quote=True) + '">Download fixture</a>', "text/html")
        elif path == "/download-release":
            with self.download_lock:
                self.downloads.setdefault(target.query, Event()).set()
            self.reply("released")
        else:
            super().do_GET()

    def download(self, key):
        chunk = b"CefSharp download fixture\n" * 4096
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Disposition", 'attachment; filename="fixture.txt"')
        self.send_header("Content-Length", str(len(chunk) * 2))
        self.end_headers()
        with self.download_lock:
            release = self.downloads.setdefault(key, Event())
        try:
            self.wfile.write(chunk)
            self.wfile.flush()
            if release.wait(20):
                self.wfile.write(chunk)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass

    def reply(self, value, content_type="text/plain; charset=utf-8"):
        body = value.encode()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("directory")
    options = parser.parse_args()
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=options.directory)) as server:
        print(f"Serving on port {server.server_port}", flush=True)
        server.serve_forever()
