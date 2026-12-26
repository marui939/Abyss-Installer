from pathlib import Path
import hashlib
import json
import os
import re
import sys

RSDS = b"RSDS"


def find_rsds_path(data: bytes, start: int):
    path_start = start + 24
    if path_start >= len(data):
        return None
    limit = min(len(data), path_start + 520)
    end = data.find(b"\x00", path_start, limit)
    if end <= path_start:
        return None
    raw = bytes(data[path_start:end])
    try:
        path = raw.decode("utf-8")
    except UnicodeDecodeError:
        return None
    if not re.match(r"^[A-Za-z]:\\", path) or not path.lower().endswith(".pdb"):
        return None
    if any(ord(ch) < 32 for ch in path):
        return None
    return path_start, end, path


def find_rsds_paths(data: bytes):
    paths = []
    for match in re.finditer(re.escape(RSDS), data):
        found = find_rsds_path(data, match.start())
        if found:
            paths.append(found[2])
    return paths


def scrub_rsds(data: bytearray) -> int:
    changed = 0
    for match in list(re.finditer(re.escape(RSDS), bytes(data))):
        start = match.start()
        found = find_rsds_path(data, start)
        if not found:
            continue
        _, end, _ = found
        data[start:end] = b"\x00" * (end - start)
        changed += 1
    return changed


def scrub_file(path: Path) -> int:
    raw = path.read_bytes()
    if len(raw) < 2 or raw[:2] != b"MZ":
        return 0
    data = bytearray(raw)
    changed = scrub_rsds(data)
    if changed:
        assert len(data) == len(raw)
        path.write_bytes(bytes(data))
    return changed


def delta(root: Path, baseline_path: Path) -> int:
    baseline = {entry["path"].lower(): entry["sha256"].lower() for entry in json.loads(baseline_path.read_text("utf-8"))["files"]}
    total_files = 0
    total_entries = 0
    for path in sorted(p for p in root.rglob("*") if p.is_file() and p.suffix.lower() != ".pdb"):
        relative = path.relative_to(root).as_posix()
        before = hashlib.sha256(path.read_bytes()).hexdigest()
        if relative.lower() in baseline and baseline[relative.lower()] == before:
            continue
        changed = scrub_file(path)
        if changed:
            total_files += 1
            total_entries += changed
            print(f"    scrubbed {changed} debug path record(s): {relative}")
    print(f"    binary scrub complete: files={total_files} records={total_entries}")
    return 0


def scrub(paths) -> int:
    total = 0
    for raw_path in paths:
        path = Path(raw_path)
        if not path.is_file():
            raise SystemExit(f"missing binary: {path}")
        count = scrub_file(path)
        total += count
        print(f"    scrubbed {count} debug path record(s): {path.name}")
    return 0


def verify(paths) -> int:
    identifiers = [os.environ.get("USERNAME", ""), os.environ.get("COMPUTERNAME", ""), os.environ.get("USERPROFILE", "")]
    needles = []
    for index, item in enumerate(identifiers):
        if not item:
            continue
        lower = item.lower()
        if index == 0 and len(item) < 5:
            # Short usernames are checked only in path/account contexts to avoid random byte matches.
            contexts = [f"c:\\users\\{lower}", f"c:/users/{lower}", f"users\\{lower}", f"users/{lower}", f"\\{lower}\\", f"{lower}@localhost"]
            for value in contexts:
                needles.append(value.encode("utf-8"))
                needles.append(value.encode("utf-16le"))
            continue
        if len(item) < 5:
            continue
        for value in (lower, lower.replace("\\", "/")):
            needles.append(value.encode("utf-8"))
            needles.append(value.encode("utf-16le"))
    identifier_hits = 0
    debug_path_hits = 0
    for raw_path in paths:
        path = Path(raw_path)
        raw = path.read_bytes()
        data = raw.lower()
        for needle in needles:
            count = data.count(needle)
            if count:
                print(f"    sensitive identifier remains in {path.name}: count={count}")
                identifier_hits += count
        debug_paths = find_rsds_paths(raw)
        if debug_paths:
            print(f"    debug symbol path remains in {path.name}: count={len(debug_paths)}")
            debug_path_hits += len(debug_paths)
    print(f"    privacy scan: files={len(list(paths))} identifierHits={identifier_hits} debugPathHits={debug_path_hits}")
    return 1 if identifier_hits or debug_path_hits else 0


def main(argv):
    if len(argv) >= 2 and argv[1] == "--delta" and len(argv) == 4:
        return delta(Path(argv[2]), Path(argv[3]))
    if len(argv) >= 2 and argv[1] in {"--file", "--verify"}:
        paths = argv[2:]
        if not paths:
            raise SystemExit("no file specified")
        return scrub(paths) if argv[1] == "--file" else verify(paths)
    raise SystemExit("usage: sanitize-binaries.py --delta ROOT BASELINE | --file PATH... | --verify PATH...")


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
