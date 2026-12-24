"""Linux only. Synthetic credentials only, never calls a real CLI or reads a real user profile."""
import asyncio
import base64
import json
import os
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import AsyncMock

from codex_session import Session, serve


class SessionTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.dir = Path(d.name)
        self.path = self.dir / "auth.json"
        self.session = Session(self.dir, self.dir / "not-installed")
        self.session.refresh = AsyncMock()

    def write(self, ttl=3600, account="test", mode="chatgpt"):
        data = json.dumps(dict(exp=int(time.time())+ttl)).encode()
        access = "fake." + base64.urlsafe_b64encode(data).decode().rstrip("=") + ".test"
        token = dict(access_token=access, account_id=account, refresh_token="must-not-cross")
        temp = self.dir / "new"
        temp.write_text(json.dumps(dict(auth_mode=mode, tokens=token)))
        temp.chmod(0o600)
        temp.replace(self.path)
        return access

    async def test_rotation_logout_permissions(self):
        s = self.session
        self.assertFalse(s.session(b"session\n"))
        access = self.write()
        reply = json.loads(s.session(b"session\n"))
        self.assertEqual(set(reply), {"access", "account", "expires"})
        self.assertEqual(reply["access"], access)
        self.assertFalse(s.session(b"other\n"))
        self.path.chmod(0o644)
        self.assertFalse(s.session(b"session\n"))
        self.write(mode="apikey")
        self.assertFalse(s.session(b"session\n"))
        self.write(account="next")
        self.assertEqual(json.loads(s.session(b"session\n"))["account"], "next")
        self.path.unlink()
        self.assertFalse(s.session(b"session\n"))

    async def test_reject_refresh_and_cooldown(self):
        s = self.session
        self.write()
        digest = s.read()[0]
        self.assertFalse(s.session(b"rejected " + digest.encode() + b"\n"))
        for _ in range(25):
            self.assertFalse(s.session(b"session\n"))
        await s.job
        s.refresh.assert_awaited_once()
        self.write(1500)
        s.session(b"rejected " + digest.encode() + b"\n")
        self.assertTrue(s.session(b"session\n"))
        self.write(-100)
        self.assertFalse(s.session(b"session\n"))
        s.refresh.assert_awaited_once()

    async def test_near_expiry(self):
        self.write(300)
        self.assertTrue(self.session.session(b"session\n"))
        await self.session.job
        self.session.refresh.assert_awaited_once()

    async def test_socket_checks_peer(self):
        self.write()
        for uid in [os.getuid(), os.getuid()+1]:
            endpoint = self.dir / "runtime" / str(uid)
            task = asyncio.create_task(serve(self.session, uid, endpoint))
            try:
                for _ in range(50):
                    await asyncio.sleep(.01)
                    if endpoint.is_socket():
                        break
                r, w = await asyncio.open_unix_connection(endpoint)
                try:
                    w.write(b"session\n")
                    result = await asyncio.wait_for(r.read(4096), 2)
                except ConnectionError:
                    result = b""
                finally:
                    w.close()
                self.assertEqual(bool(result), uid == os.getuid())
            finally:
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)


if __name__ == "__main__":
    unittest.main()
