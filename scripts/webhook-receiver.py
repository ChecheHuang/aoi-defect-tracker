# 本機示範用的假 webhook 接收端：把收到的 POST 內容印到 stdout（docker compose logs webhook-receiver 看得到），一律回 200。
# 只給示範告警用，不轉送到任何外部服務。
import json
from http.server import BaseHTTPRequestHandler, HTTPServer

PORT = 8080


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        try:
            text = json.loads(body).get("text")
        except (ValueError, AttributeError):
            text = None
        print(f"收到 webhook {self.path}：{text if text is not None else body!r}", flush=True)
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b'{"ok":true}')

    # 不印每個請求的存取紀錄，只留上面那一行
    def log_message(self, format, *args):
        pass


print(f"假 webhook 接收端在 :{PORT} 等待告警", flush=True)
HTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
