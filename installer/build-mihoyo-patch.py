from pathlib import Path
import hashlib
import io
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile

REPO = Path(__file__).resolve().parent.parent
WORK = REPO / "artifacts" / "miHoYoLauncherInjection"
PATCHED_DIR = WORK / "patched-feapp"
ORIGINAL = REPO / "backups" / "miHoYoLauncher-1.20.1.392-original" / "feapp.dat"
LEAN = WORK / "feapp-patched-lean.dat"
PATCH = WORK / "mihoyo.patch.bin"
SEVEN_ZIP = Path(r"C:\Program Files\7-Zip\7z.exe")
ARCHIVE_PASSWORD = os.environ.get("ABYSS_MIHOYO_ARCHIVE_PASSWORD", "")
if not ARCHIVE_PASSWORD:
    raise SystemExit("set ABYSS_MIHOYO_ARCHIVE_PASSWORD before running this maintenance script")


def parse_zip(data):
    infos = []
    pos = 0
    while data[pos:pos + 4] == b"PK\x03\x04":
        _, _, _, _, _, _, _, csize, _, name_len, extra_len = struct.unpack_from("<IHHHHHIIIHH", data, pos)
        end = pos + 30 + name_len + extra_len + csize
        infos.append((pos, end))
        pos = end
    return infos, pos


def parse_records(data):
    infos = []
    pos = 0
    while data[pos:pos + 4] == b"PK\x03\x04":
        _, _, _, _, _, _, _, csize, _, name_len, extra_len = struct.unpack_from("<IHHHHHIIIHH", data, pos)
        name = data[pos + 30:pos + 30 + name_len].decode("utf-8")
        end = pos + 30 + name_len + extra_len + csize
        infos.append({"name": name, "local": data[pos:end], "pos": pos})
        pos = end
    cd_offset = pos
    centrals = []
    while data[pos:pos + 4] == b"PK\x01\x02":
        name_len, extra_len, comment_len = struct.unpack_from("<HHH", data, pos + 28)
        size = 46 + name_len + extra_len + comment_len
        name = data[pos + 46:pos + 46 + name_len].decode("utf-8")
        centrals.append({"name": name, "raw": data[pos:pos + size]})
        pos += size
    assert data[pos:pos + 4] == b"PK\x05\x06"
    return infos, centrals, cd_offset


for name in ("abyss-injection.css", "abyss-injection.js"):
    shutil.copyfile(WORK / "web" / name, PATCHED_DIR / name)

with tempfile.TemporaryDirectory(prefix="abyss-lean-") as temp_name:
    temp = Path(temp_name)
    for name in ("index.html", "abyss-injection.css", "abyss-injection.js"):
        shutil.copyfile(PATCHED_DIR / name, temp / name)
    temp_zip = temp / "records.zip"
    subprocess.run([str(SEVEN_ZIP), "a", "-tzip", "-mem=ZipCrypto", f"-p{ARCHIVE_PASSWORD}", "-mx=9", str(temp_zip), "*"], cwd=temp, check=True, stdout=subprocess.DEVNULL)
    temp_data = temp_zip.read_bytes()
    temp_infos, temp_cd, temp_cd_offset = parse_records(temp_data)
    new_records = {item["name"]: item for item in temp_infos}
    new_central = {item["name"]: item["raw"] for item in temp_cd}

orig = ORIGINAL.read_bytes()
orig_infos, orig_cd, orig_cd_offset = parse_records(orig)
assert len(orig_infos) == 48 and orig_infos[41]["name"] == "index.html"
for name, info in new_records.items():
    pos, end = info["pos"], info["pos"] + len(info["local"])
    print(f"new record {name}: {end - pos} bytes")

idx = 41
idx_offset = orig_infos[idx]["pos"]
next_offset = orig_infos[idx + 1]["pos"]
new_index_local = new_records["index.html"]["local"]
new_extras = new_records["abyss-injection.css"]["local"] + new_records["abyss-injection.js"]["local"]

lean = bytearray()
lean += orig[:idx_offset]
new_index_offset = len(lean)
lean += new_index_local
suffix_new_start = len(lean)
lean += orig[next_offset:orig_cd_offset]
after_suffix = len(lean)
css_offset = after_suffix
lean += new_extras
central_start = len(lean)


def patch_offset(raw, offset):
    result = bytearray(raw)
    struct.pack_into("<I", result, 42, offset)
    return bytes(result)


prefix_cd_len = sum(len(item["raw"]) for item in orig_cd[:idx])
lean += orig_cd_offset and orig[orig_cd_offset:orig_cd_offset + prefix_cd_len]
lean += patch_offset(new_central["index.html"], new_index_offset)
shift = suffix_new_start - next_offset
for i in range(idx + 1, len(orig_infos)):
    new_offset = orig_infos[i]["pos"] + shift
    lean += patch_offset(orig_cd[i]["raw"], new_offset)
lean += patch_offset(new_central["abyss-injection.css"], css_offset)
lean += patch_offset(new_central["abyss-injection.js"], css_offset + len(new_records["abyss-injection.css"]["local"]))
central_length = len(lean) - central_start
entry_count = len(orig_infos) + 2
lean += struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, entry_count, entry_count, central_length, central_start, 0)
lean = bytes(lean)

with zipfile.ZipFile(io.BytesIO(lean)) as archive:
    files = [item for item in archive.infolist() if not item.is_dir()]
    assert len(files) == 50
    for info in files:
        decrypted = archive.read(info.filename, pwd=ARCHIVE_PASSWORD.encode())
        assert decrypted == (PATCHED_DIR / info.filename).read_bytes(), info.filename

pieces = []
cursor = 0


def add_copy(src, length):
    global cursor
    if length <= 0:
        return
    assert lean[cursor:cursor + length] == orig[src:src + length]
    pieces.append(("copy", src, length))
    cursor += length


def add_literal(data):
    global cursor
    assert lean[cursor:cursor + len(data)] == data
    if pieces and pieces[-1][0] == "literal":
        pieces[-1] = ("literal", pieces[-1][1] + data)
    else:
        pieces.append(("literal", data))
    cursor += len(data)


add_copy(0, idx_offset)
add_literal(lean[cursor:orig_infos[42]["pos"] + shift])
add_copy(next_offset, orig_cd_offset - next_offset)
add_literal(lean[cursor:central_start])
add_copy(orig_cd_offset, prefix_cd_len)
add_literal(lean[cursor:])
assert cursor == len(lean)

buffer = io.BytesIO()
buffer.write(b"ABPF1\x00")
buffer.write(struct.pack("<QQ", len(orig), len(lean)))
buffer.write(hashlib.sha256(orig).digest())
buffer.write(hashlib.sha256(lean).digest())
buffer.write(struct.pack("<I", len(pieces)))
for piece in pieces:
    if piece[0] == "copy":
        buffer.write(struct.pack("<BQI", 0, piece[1], piece[2]))
    else:
        buffer.write(struct.pack("<BI", 1, len(piece[1])))
        buffer.write(piece[1])
PATCH.write_bytes(buffer.getvalue())
LEAN.write_bytes(lean)
print(f"lean={len(lean)} bytes sha256={hashlib.sha256(lean).hexdigest()}")
print(f"patch={len(buffer.getvalue())} bytes sha256={hashlib.sha256(buffer.getvalue()).hexdigest()}")
