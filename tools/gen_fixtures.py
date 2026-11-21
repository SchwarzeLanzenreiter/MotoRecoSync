"""Makes the test fixtures (src/MotoRecoSync.Tests/fixtures) with the server's own encoder (MotoRecoCloud tools/mrcloud/codec.py).

    python tools/gen_fixtures.py <path to MotoRecoCloud>/tools

The data is synthetic (no real ride, no real position). Each fixture: <name>.dat (the expected .dat) and <name>.<n>.mrc.z (its chunks as the server stores them).
"""
import sys, hashlib, json
from pathlib import Path
sys.path.insert(0, sys.argv[1])
import numpy as np
from mrcloud import codec

out = Path(__file__).resolve().parent.parent / "src" / "MotoRecoSync.Tests" / "fixtures"
out.mkdir(parents=True, exist_ok=True)
rng = np.random.default_rng(20261121)


def make(n, odd):
    recs = np.zeros(n, codec.DT)
    ids = np.array([0x7F0, 0x7F1, 0x7F3, 0x293, 0x10C, 0x174, 0x29C, 0x2BC, 0x7FF], np.uint16)
    pick = rng.choice(ids, n)
    t = (1_700_000_000 << 16) + np.cumsum(rng.integers(0, 700, n)).astype(np.uint64)
    if odd:
        # time going backwards and a wrap of the 48-bit clock, a damaged record: the codec must still round-trip
        t[n // 3:] -= np.uint64(900_000)
        t[n // 2] = np.uint64((1 << 48) - 5)
        t[n // 2 + 1:] = np.uint64(40) + np.arange(len(t) - n // 2 - 1, dtype=np.uint64)
    recs["second"] = (t >> np.uint64(16)).astype(np.uint32)
    recs["mis"] = (t & np.uint64(0xFFFF)).astype(np.uint16)
    recs["id"] = pick
    recs["data"] = rng.integers(0, 256, (n, 8), dtype=np.uint8)
    return recs


manifest = {}


def write(name, recs, keep_dat):
    buf = recs.tobytes()
    if keep_dat:
        (out / f"{name}.dat").write_bytes(buf)
    chunks = 0
    for n, s, part in codec.split_chunks(buf):
        z = codec.deflate(codec.encode_can_chunk(part, s))
        (out / f"{name}.{n}.mrc.z").write_bytes(z)
        chunks += 1
        print(name, n, len(part), "records", len(z), "bytes")
    manifest[name] = {"records": len(recs), "chunks": chunks, "crc32": f"{codec.crc32_of(buf):08X}", "sha256": hashlib.sha256(buf).hexdigest()}


write("small", make(5_000, odd=True), keep_dat=True)
# two chunks: 300,000 + 37 records, mostly one repeating pattern so the fixture stays small
big = make(300_037, odd=False)
big["id"] = np.tile(np.array([0x293, 0x10C, 0x174, 0x29C], np.uint16), 300_037 // 4 + 1)[:300_037]
big["data"] = np.tile(np.arange(8, dtype=np.uint8), (300_037, 1))
big["data"][::97, 3] = rng.integers(0, 256, len(big["data"][::97]), dtype=np.uint8)
write("two", big, keep_dat=False)  # 4.8 MB: only its SHA-256 and CRC32 are kept
(out / "manifest.json").write_text(json.dumps(manifest, indent=2))
