#!/usr/bin/python3 -I
"""Personal Linux host only. Local Codex owns login and refresh. No public listener."""
import argparse
import asyncio
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import resource
import socket
import stat
import struct
import time


class Session:
    def __init__(self, home, cli):
        self.home = home
        self.cli = cli
        self.signature = self.value = self.rejected = self.job = None
        self.next_refresh = 0

    def read(self):
        # Only the owner's Codex login is trusted. No caller-chosen filenames or API keys.
        try:
            path = self.home / "auth.json"
            st = path.lstat()
            if (not stat.S_ISREG(st.st_mode) or st.st_uid != os.getuid() or
                    st.st_mode & 0o077 or st.st_size > 256 * 1024):
                raise ValueError()
            signature = (st.st_dev, st.st_ino, st.st_mtime_ns, st.st_size)
            if signature == self.signature:
                return self.value
            with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as f:
                fs = os.fstat(f.fileno())
                if ((fs.st_dev, fs.st_ino, fs.st_mtime_ns, fs.st_size) != signature or
                        fs.st_mode & 0o077 or fs.st_uid != os.getuid()):
                    raise ValueError()
                auth = json.loads(f.read(256 * 1024))
            if auth.get("auth_mode") != "chatgpt" or auth.get("OPENAI_API_KEY"):
                raise ValueError()
            access = auth["tokens"]["access_token"]
            account = auth["tokens"]["account_id"]
            if (not re.fullmatch(r"[a-zA-Z0-9_.-]{1,16384}", access) or
                    not re.fullmatch(r"[a-zA-Z0-9_-]{1,256}", account)):
                raise ValueError()
            # exp is only a scheduling hint. Authentication stays with the fixed first-party origin.
            expires = json.loads(base64.urlsafe_b64decode(access.split(".")[1] + "==="))["exp"]
            if type(expires) is not int:
                raise ValueError()
            self.signature = signature
            self.value = (hashlib.sha256(access.encode("ascii")).hexdigest(), expires,
                          json.dumps(dict(access=access, account=account, expires=expires)).encode("ascii"))
            return self.value
        except (OSError, AttributeError, KeyError, IndexError, ValueError, TypeError, RecursionError):
            self.signature = self.value = None
            return None

    async def refresh(self):
        # One local CLI subprocess owns the refresh transaction. No manual OAuth exchange,
        # refresh token export, listening app-server or user-controlled command.
        proc = None
        try:
            proc = await asyncio.create_subprocess_exec(
                str(self.cli), "app-server", "--listen", "stdio://",
                env={"HOME": str(Path.home()), "PATH": "/usr/local/bin:/usr/bin:/bin",
                     "CODEX_HOME": str(self.home), "RUST_LOG": "off"},
                cwd=str(self.home), stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.DEVNULL, limit=1024 * 1024)
            async def rpc(method, params, index=None):
                message = dict(method=method, params=params)
                if index is not None:
                    message["id"] = index
                proc.stdin.write(json.dumps(message).encode() + b"\n")
                await proc.stdin.drain()
                if index is not None:
                    while line := await proc.stdout.readline():
                        frame = json.loads(line)
                        if frame.get("id") == index and "method" not in frame:
                            if "result" not in frame:
                                raise ValueError()
                            return
                    raise EOFError()
            async with asyncio.timeout(40):
                await rpc("initialize", {"clientInfo": {"name": "llmgateway", "version": "0.2.0"}}, 1)
                await rpc("initialized", {})
                await rpc("account/read", {"refreshToken": True}, 2)
            self.signature = None
        except Exception:
            print("Codex refresh unsuccessful. Check the server login.", flush=True)
        finally:
            if proc is not None:
                if proc.stdin:
                    proc.stdin.close()
                try:
                    await asyncio.wait_for(proc.wait(), 3)
                except TimeoutError:
                    if proc.returncode is None:
                        proc.kill()
                    await proc.wait()

    def session(self, command):
        entry = self.read()
        if not entry:
            return b""
        digest, expires, payload = entry
        if command == b"rejected " + digest.encode() + b"\n":
            self.rejected = digest
        elif command != b"session\n":
            return b""
        left = expires - time.time()
        rejected = self.rejected == digest
        if (rejected or left < 900) and time.monotonic() >= self.next_refresh:
            if not self.job or self.job.done():
                self.next_refresh = time.monotonic() + 120
                self.job = asyncio.create_task(self.refresh())
        return b"" if rejected or left <= 5 else payload


async def serve(session, peer_uid, endpoint):
    async def handle(reader, writer):
        try:
            creds = writer.get_extra_info("socket").getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12)
            if struct.unpack("3i", creds)[1] != peer_uid:
                return
            async with asyncio.timeout(2):
                command = await reader.readline()
                data = session.session(command)
                if data:
                    writer.write(data)
                    await writer.drain()
        except Exception:
            pass  # Never log request bytes, authorization or JSON errors.
        finally:
            writer.close()

    endpoint.parent.mkdir(mode=0o700, exist_ok=True)
    if endpoint.parent.is_symlink() or endpoint.parent.stat().st_uid != os.getuid():
        raise PermissionError("Unsafe socket directory")
    # Private parent (XDG_RUNTIME_DIR, 0700), read-only bind of just this inner directory.
    endpoint.parent.chmod(0o711)
    if endpoint.is_socket():
        endpoint.unlink()
    server = await asyncio.start_unix_server(handle, path=str(endpoint), limit=128)
    endpoint.chmod(0o622)
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    os.umask(0o077)
    parser = argparse.ArgumentParser()
    parser.add_argument("--peer-uid", type=int, required=True)
    parser.add_argument("--socket", type=Path, required=True)
    parser.add_argument("--cli", type=Path, required=True)
    args = parser.parse_args()
    if not args.cli.is_absolute() or not args.socket.is_absolute() or args.peer_uid <= 0:
        parser.error("Use an explicit non-root peer UID and absolute paths")
    asyncio.run(serve(Session(Path.home() / ".codex", args.cli), args.peer_uid, args.socket))
