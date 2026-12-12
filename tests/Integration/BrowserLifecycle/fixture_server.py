"""Static fixture pages and loopback endpoints shared by the CEF verifiers."""

import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit


class FixtureHandler(SimpleHTTPRequestHandler):
    def do_GET(self):
        path = urlsplit(self.path).path
        if path == "/cookie":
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
        elif path == "/request-filter":
            self.reply("filter body")
        elif path in ("/request-original", "/request-cancel"):
            self.reply("unexpected")
        else:
            super().do_GET()

    def reply(self, value):
        body = value.encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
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
