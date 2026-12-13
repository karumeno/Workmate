"""Exercise the published share service with a temporary SQLite database and synthetic mail."""

import contextlib
import base64
import datetime
import hashlib
import json
import os
from pathlib import Path
import secrets
import re
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request


def request(base, path, data=None, headers=None):
    req = urllib.request.Request(base + path, data=data, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=3) as response:
            return response.status, response.headers, response.read()
    except urllib.error.HTTPError as response:
        return response.code, response.headers, response.read()


@contextlib.contextmanager
def start(dotnet, dll, database, log, token):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    env = os.environ.copy()
    env.pop("ConnectionStrings__ShareMySql", None)
    env.update(ASPNETCORE_URLS=base, Share__PublicBaseUrl="https://share.example.test",
               Share__UploadToken=token, Share__SqlitePath=str(database))
    with log.open("w+b") as output:
        process = subprocess.Popen([dotnet, str(dll)], cwd=dll.parent, env=env,
                                   stdout=output, stderr=subprocess.STDOUT,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        try:
            for _ in range(80):
                if process.poll() is not None:
                    break
                try:
                    if request(base, "/health")[0] == 200:
                        break
                except OSError:
                    pass
                time.sleep(.1)
            else:
                raise RuntimeError("Share server timed out during startup")
            if process.poll() is not None:
                output.seek(0)
                raise RuntimeError(output.read().decode("utf-8", errors="replace"))
            yield base
        finally:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=10)


def main(dotnet, dll):
    token = secrets.token_hex(32)
    boundary = "test-" + secrets.token_hex(8)
    attachment = b"synthetic attachment"
    image = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jx1sAAAAASUVORK5CYII=")
    parts = [attachment, image]
    manifest = {
        "emails": [{"subject": "<script>example</script>", "sender": "测试",
                    "sentAtMs": 0, "body": "<img src=remote> & plain"},
                   {"subject": "报价与交付计划", "sender": "项目组",
                    "sentAtMs": 1795572000000, "body": "纯文本正文",
                    "html": '<p style="color:red">项目更新</p><table><tr><td>报价明细</td></tr></table>'
                            '<img src="cid:sample%40test" alt="示例"><img src="https://outside.test/track.png">'
                            '<img src="cid:text@test"><script>discard-me</script>'}],
        "files": [{"emailIndex": 1, "name": "example.txt", "sizeBytes": len(attachment), "contentId": "text@test"},
                  {"emailIndex": 1, "name": "logo.png", "sizeBytes": len(image), "contentId": "sample@test", "isInline": True}],
    }

    def multipart():
        return (
            b"".join(f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="part-{i}"\r\n\r\n'.encode()
                     + data + b"\r\n" for i, data in enumerate(parts))
            + f'--{boundary}\r\nContent-Disposition: form-data; name="manifest"\r\n\r\n'.encode()
            + json.dumps(manifest, ensure_ascii=False).encode()
            + f"\r\n--{boundary}--\r\n".encode()
        )

    with tempfile.TemporaryDirectory(prefix="workmate-share-test-") as temporary:
        database, log = (Path(temporary) / name for name in ("share.db", "server.log"))
        with start(dotnet, dll, database, log, token) as base:
            headers = {"Content-Type": f"multipart/form-data; boundary={boundary}"}
            assert request(base, "/api/shares", multipart(), headers)[0] == 401
            headers["Authorization"] = "Bearer " + token
            manifest["files"][0]["sizeBytes"] += 1
            assert request(base, "/api/shares", multipart(), headers)[0] == 400
            manifest["files"][0]["sizeBytes"] -= 1
            for invalid in [0, 1441, 1.5, "60"]:
                manifest["expiresInMinutes"] = invalid
                status, _, payload = request(base, "/api/shares", multipart(), headers)
                assert status == 400, (invalid, status, payload)
            del manifest["expiresInMinutes"]
            assert json.loads(request(base, "/health")[2])["shareProtocol"] == 2
            before = datetime.datetime.now(datetime.timezone.utc)
            code, _, payload = request(base, "/api/shares", multipart(), headers)
            assert code == 201, (code, payload)
            result = json.loads(payload)
            after = datetime.datetime.now(datetime.timezone.utc)
            expiry = datetime.datetime.fromisoformat(result["expiresAtUtc"])
            assert before.timestamp() + 3599 <= expiry.timestamp() <= after.timestamp() + 3600
            assert result["url"].startswith("https://share.example.test/s/")
            path = "/s/" + result["url"].rsplit("/", 1)[-1]
            assert re.fullmatch(r"/s/[A-Za-z0-9_-]{16}", path)
            code, page_headers, html = request(base, path)
            assert code == 200 and b"&lt;script&gt;" in html
            assert b"class='table-scroll'" in html and b"<table>" in html and b"<details class='contents'" in html
            assert b"outside.test" not in html and b"discard-me" not in html and b"color:red" not in html
            assert (path + "/inline/1").encode() in html
            assert "noindex" in page_headers["X-Robots-Tag"]
            script = re.search(rb"<script>(.*?)</script>", html, re.S)[1]
            script_hash = base64.b64encode(hashlib.sha256(script).digest()).decode()
            assert "'sha256-" + script_hash + "'" in page_headers["Content-Security-Policy"]
            assert "no-store" in page_headers["Cache-Control"] and page_headers["Referrer-Policy"] == "no-referrer"
            code, file_headers, data = request(base, path + "/files/0")
            assert code == 200 and data == attachment and "attachment;" in file_headers["Content-Disposition"]
            code, image_headers, data = request(base, path + "/inline/1")
            assert code == 200 and data == image and image_headers["Content-Type"] == "image/png"
            assert request(base, path + "/inline/0")[0] == 404
            assert request(base, path + "/files/13")[0] == 404
            manifest["expiresInMinutes"] = 15
            before = datetime.datetime.now(datetime.timezone.utc)
            code, _, payload = request(base, "/api/shares", multipart(), headers)
            assert code == 201
            expiry = datetime.datetime.fromisoformat(json.loads(payload)["expiresAtUtc"])
            after = datetime.datetime.now(datetime.timezone.utc)
            assert before.timestamp() + 899 <= expiry.timestamp() <= after.timestamp() + 900
            legacy_path = "/s/" + "a" * 64
            legacy_hash = hashlib.sha256(legacy_path[3:].encode()).hexdigest().upper()
            with contextlib.closing(sqlite3.connect(database)) as db, db:
                stored = db.execute("SELECT token_hash FROM mail_shares").fetchone()[0]
                assert stored != path[3:] and len(stored) == 64
                db.execute("INSERT INTO mail_shares VALUES (?,?,?)", (legacy_hash, int(expiry.timestamp() * 1000),
                    '{"emails":[{"subject":"Old share","sender":"Legacy","sentAtMs":0,"body":"Original text"}],"files":[]}'))
            assert b"Original text" in request(base, legacy_path)[2]
            with contextlib.closing(sqlite3.connect(database)) as db, db:
                db.execute("UPDATE mail_shares SET expires_at_ms=0")
            assert request(base, path)[0] == 404
            assert request(base, path + "/files/0")[0] == 404
            assert request(base, path + "/inline/1")[0] == 404
        with start(dotnet, dll, database, log, token):
            for _ in range(40):
                with contextlib.closing(sqlite3.connect(database)) as db:
                    counts = db.execute("SELECT (SELECT count(*) FROM mail_shares), (SELECT count(*) FROM mail_share_files)").fetchone()
                if counts == (0, 0):
                    break
                time.sleep(.1)
            assert counts == (0, 0), counts
    print("Share service verified: responsive template, safe HTML, inline image and download, 16-character links, "
          "default/custom expiration, legacy links and cascade cleanup.")


if __name__ == "__main__":
    main(sys.argv[1], Path(sys.argv[2]).resolve())
