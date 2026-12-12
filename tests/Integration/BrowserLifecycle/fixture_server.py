"""Static fixture pages and loopback endpoints shared by the CEF verifiers."""

import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit


class FixtureHandler(SimpleHTTPRequestHandler):
    def do_GET(self):
        if urlsplit(self.path).path == "/cookie":
            self.reply(self.headers.get("Cookie", ""))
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
