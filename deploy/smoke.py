"""Run against a local Linux image and a fresh volume. No upstream calls."""
import http.client
import json
import os
import secrets
import subprocess
import sys
import time
import tempfile
import uuid
from pathlib import Path

engine = os.getenv("ENGINE", "docker")
image = sys.argv[1]
volume = "gateway-test-" + secrets.token_hex(10)
key = secrets.token_hex(32)
reader = secrets.token_hex(32)


def cli(*args):
    return subprocess.check_output([engine, *args], text=True).strip()


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def request(path, status, auth=None, body=None, device=None):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
    headers = {"Content-Type": "application/json"}
    if auth:
        headers["Authorization"] = "Bearer " + auth
    if device:
        headers["X-Gateway-Key"] = device
    conn.request("POST" if body else "GET", path, body, headers)
    response = conn.getresponse()
    data = response.read()
    conn.close()
    check(response.status == status, f"{path} returned {response.status}")
    return data


temp = tempfile.TemporaryDirectory()
secret = Path(temp.name, "fake-admin")
secret.write_text(key + "\n", encoding="ascii")
secret.chmod(0o644)  # Synthetic only. Linux CI containers run under another UID.
cli("volume", "create", volume)
try:
    for phase in ("create", "restart", "missing"):
        target = "/run/secrets/admin"
        configured = target if phase != "missing" else target + ".missing"
        cid = cli("run", "-d", "--pull=never", "--read-only", "--cap-drop=ALL",
                  "--security-opt=no-new-privileges", "--tmpfs", "/tmp:rw,noexec,nosuid,size=32m",
                  "-v", volume + ":/data", "-p", "127.0.0.1::8080",
                  "-v", str(secret) + ":" + target + ":ro",
                  "-e", "Gateway__AdminKeyFile=" + configured,
                  "-e", "Gateway__AdminApiKeys__0__Key=" + reader,
                  "-e", "Gateway__AdminApiKeys__0__ReadOnly=true", image)
        try:
            port = int(cli("port", cid, "8080/tcp").split(":")[-1])
            for _ in range(60):
                state = json.loads(cli("inspect", cid))[0]["State"]
                check(state["Running"], "gateway exited")
                if state.get("Health", {}).get("Status") == "healthy":
                    break
                time.sleep(1)
            else:
                raise RuntimeError("image health check timed out")
            check(cli("exec", cid, "id", "-u") != "0", "running as root")
            cli("exec", cid, "sh", "-ec",
                'test -s /data/gateway.db && test ! -d /app/logs && '
                'test -z "$(find /app -iname "appsettings*" -o -name "*.db*" -o -name "*.pdb")"')
            request("/health", 200)
            request("/admin/apikeys", 401)
            request("/v1/models", 403)
            request("/admin/providers", 403, key)
            if phase == "missing":
                request("/admin/apikeys", 401, reader)
                request("/admin/apikeys", 401, key)
                continue
            request("/admin/apikeys", 403, reader, '{"name":"forbidden"}')
            if phase == "create":
                device = json.loads(request("/admin/apikeys", 201, key, '{"name":"smoke-device"}'))
                report = json.dumps(dict(eventId=str(uuid.uuid4()), model="gpt-5", status="completed",
                                         durationMs=1, inputTokens=2, outputTokens=1,
                                         cachedInputTokens=None, reasoningTokens=None))
                request("/device/usage", 401, key, report, device["key"])
                request("/device/usage", 202, None, report, device["key"])
                request("/device/usage", 202, None, report, device["key"])
            else:
                rows = json.loads(request("/admin/usage/reported", 200, reader))["rows"]
                check(len(rows) == 1 and rows[0]["deviceId"] == device["id"] and
                      rows[0]["requests"] == 1, "reported usage lost or duplicated")
            devices = json.loads(request("/admin/apikeys", 200, reader))
            check(len(devices) == 1 and devices[0]["name"] == "smoke-device", "lost device")
            check(not json.loads(request("/admin/usage", 200, reader))["rows"], "mixed usage")
            logs = subprocess.check_output([engine, "logs", cid], stderr=subprocess.STDOUT)
            check(all(value.encode() not in logs for value in (key, reader, device["key"], "smoke-device")),
                  "sensitive log")
        finally:
            cli("stop", cid)
            cli("rm", cid)
finally:
    cli("volume", "rm", volume)
    temp.cleanup()
print("Healthy, non-root, authenticated, persisted across recreation.")
