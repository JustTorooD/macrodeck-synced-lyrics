# Japanese in romaji for the lyrics server, with cutlet (UniDic through fugashi), which reads kanji by word and spells
# particles, long vowels and small tsu as romaji lyrics write them. Reached only from the lyrics server on the compose
# network: POST /romaji with a JSON list of lines, answered with the same number of lines in romaji.
import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import cutlet

# Loanwords as sung (koohii), not as spelled abroad (coffee): the reading has to match the voice.
KATSU = cutlet.Cutlet(use_foreign_spelling=False)
# cutlet keeps state while it reads a line, so one line at a time.
LOCK = threading.Lock()
MAX_BYTES = 1_000_000
MAX_LINES = 2_000


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.answer(200, "ok" if self.path == "/health" else None)

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        if self.path != "/romaji" or not 0 < length <= MAX_BYTES:
            self.answer(400, None)
            return

        try:
            lines = json.loads(self.rfile.read(length))
        except ValueError:
            lines = None
        if not isinstance(lines, list) or len(lines) > MAX_LINES or not all(isinstance(line, str) for line in lines):
            self.answer(400, None)
            return

        with LOCK:
            read = [KATSU.romaji(line, capitalize=False) if line.strip() else "" for line in lines]
        self.answer(200, read)

    def answer(self, status, body):
        data = json.dumps(body, ensure_ascii=False).encode("utf-8") if body is not None else b""
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    # Lyrics are not logged.
    def log_message(self, format, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
