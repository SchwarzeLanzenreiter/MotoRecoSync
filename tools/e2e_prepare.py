"""Puts synthetic rides on a LOCAL dev server (wrangler dev with DEV_LOGIN=1) so that the app's Core can sync them and be compared byte for byte.

    python tools/e2e_prepare.py <MotoRecoCloud>/tools http://127.0.0.1:8787 <out dir>

Writes <out dir>/src/*.dat (the originals) and <out dir>/src/phone/<ride_id>/ (the phone ride) and sends them to the server as the dev user "e2e":
the phone's login (/auth/app/dev) -> register a Pico -> `mrcloud upload` / `package-upload`. Local only: it refuses any other address.
"""
import base64, hashlib, json, os, subprocess, sys, urllib.parse, urllib.request
from pathlib import Path

tools, server, out = sys.argv[1], sys.argv[2].rstrip("/"), Path(sys.argv[3])
if not server.startswith(("http://127.0.0.1:", "http://localhost:")):
    sys.exit("local servers only")
sys.path.insert(0, tools)
import numpy as np
from mrcloud import codec

src = out / "src"
src.mkdir(parents=True, exist_ok=True)
rng = np.random.default_rng(7)


def make(n):
    recs = np.zeros(n, codec.DT)
    ids = np.array([0x293, 0x10C, 0x174, 0x29C, 0x2BC, 0x7FF], np.uint16)
    t = (1_700_000_000 << 16) + np.cumsum(rng.integers(0, 700, n)).astype(np.uint64)
    recs["second"] = (t >> np.uint64(16)).astype(np.uint32)
    recs["mis"] = (t & np.uint64(0xFFFF)).astype(np.uint16)
    recs["id"] = rng.choice(ids, n)
    recs["data"] = rng.integers(0, 256, (n, 8), dtype=np.uint8)
    return recs


files = {"20261109_091500.dat": make(5_000), "20261109_101500.dat": make(300_037), "20261110_021500.dat": make(1_200)}
for name, recs in files.items():
    (src / name).write_bytes(recs.tobytes())


def b64url(b):
    return base64.urlsafe_b64encode(b).decode().rstrip("=")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


def phone_login(name):
    verifier = b64url(os.urandom(48))
    challenge = b64url(hashlib.sha256(verifier.encode()).digest())
    q = urllib.parse.urlencode({"name": name, "code_challenge": challenge, "code_challenge_method": "S256", "state": "e2e-state-1"})
    try:
        urllib.request.build_opener(NoRedirect).open(f"{server}/auth/app/dev?{q}")
    except urllib.error.HTTPError as e:
        loc = e.headers["Location"]
    code = urllib.parse.parse_qs(urllib.parse.urlparse(loc).query)["code"][0]
    req = urllib.request.Request(f"{server}/auth/app/token", json.dumps({"code": code, "code_verifier": verifier, "label": "e2e phone"}).encode(), {"content-type": "application/json"})
    return json.load(urllib.request.urlopen(req))["token"]


def call(path, body, token):
    req = urllib.request.Request(f"{server}{path}", json.dumps(body).encode(), {"content-type": "application/json", "authorization": f"Bearer {token}"})
    return json.load(urllib.request.urlopen(req))


user_token = phone_login("e2e")
chip = "E6613852831A2B2C"
dev = call("/v1/devices/register", {"chip_id": chip, "name": "GSA テスト/1"}, user_token)["token"]


def mr(*args):
    r = subprocess.run([sys.executable, "-m", "mrcloud", "--server", server, *args], cwd=tools, capture_output=True, text=True)
    print(r.stdout.strip()[-400:])
    if r.returncode:
        sys.exit(r.stderr)


for name in files:
    mr("upload", "--token", dev, "--chip", chip, "--nonce", "CAFEBABE", str(src / name))

# a phone ride (no Pico Trip): the app's rides_pkg shape
rid = "7c1e0b2a-1111-4222-8333-944455556666"
pkg = src / "phone" / rid
pkg.mkdir(parents=True, exist_ok=True)
meta = {"v": 2, "ride_id": rid, "state": "complete", "source": "A", "time": {"unix_ms_at_start": 1_794_000_000_000},
        "ride": {"open_reason": "MANUAL_START", "close_reason": "MANUAL_STOP"}, "trips": [], "chunks": {"phone_gnss": 2}, "event_count": 0}
(pkg / "meta.json").write_text(json.dumps(meta))
(pkg / "phone_gnss_00000.mnrc.z").write_bytes(os.urandom(1500))
(pkg / "phone_gnss_00001.mnrc.z").write_bytes(os.urandom(700))
mr("package-upload", "--user-token", user_token, str(pkg))
print("prepared:", ", ".join(files), "+ phone", rid)
