from pathlib import Path
import shutil
import sys

if len(sys.argv) != 3:
    raise SystemExit("usage: sanitize-plugins.py <source> <destination>")

source = Path(sys.argv[1]).resolve()
destination = Path(sys.argv[2]).resolve()
if not source.is_dir():
    raise SystemExit("plugin source directory missing")
if source == destination:
    raise SystemExit("source and destination must differ")
if destination.exists():
    shutil.rmtree(destination)
destination.mkdir(parents=True)

REMOVE_KEYS = {"description", "developer", "author", "version", "help", "copyright", "email", "website", "url"}
ALLOWED_GENERAL_KEYS = {"name", "file", "gameversion", "supportedgameversions", "gameversions", "游戏版本", "支持游戏版本"}
ALLOWED_OPTION_KEYS = {"name", "type", "value", "presetnames1", "presetnames2", "presetnames3", "whitenames"}
KEEP_EXTENSIONS = {".dll", ".disabled", ".exe", ".dat", ".bin", ".gif", ".png", ".jpg", ".json", ".ini"}
removed_files = []
removed_keys = 0
configs = 0
copied = 0

for plugin_dir in sorted(p for p in source.iterdir() if p.is_dir()):
    target_dir = destination / plugin_dir.name
    target_dir.mkdir(parents=True, exist_ok=True)
    for file in sorted(p for p in plugin_dir.rglob("*") if p.is_file()):
        relative = file.relative_to(plugin_dir)
        suffix = file.suffix.lower()
        if file.name.lower() == "config.ini":
            if relative.parent != Path("."):
                continue
            raw = file.read_text(encoding="utf-8-sig", errors="strict")
            output = []
            section = ""
            has_file = False
            for line in raw.splitlines():
                stripped = line.strip()
                if not stripped or stripped.startswith((";", "#")):
                    continue
                if stripped.startswith("[") and stripped.endswith("]"):
                    section = stripped[1:-1].strip()
                    output.append(f"[{section}]")
                    continue
                if "=" not in line:
                    continue
                key, value = line.split("=", 1)
                key = key.strip()
                if not key or key.lower() in REMOVE_KEYS:
                    removed_keys += 1
                    continue
                key_lower = key.lower()
                if section.lower() == "general":
                    if key_lower not in ALLOWED_GENERAL_KEYS:
                        removed_keys += 1
                        continue
                    if key_lower == "file":
                        has_file = True
                elif key_lower not in ALLOWED_OPTION_KEYS:
                    removed_keys += 1
                    continue
                value_text = value.strip().replace("\x00", "")
                if len(value_text) > 512 or "\r" in value_text or "\n" in value_text:
                    raise SystemExit(f"unsafe option value in {file}")
                output.append(f"{key} = {value_text}")
            if not has_file:
                raise SystemExit(f"missing General/File in {file}")
            target = target_dir / "config.ini"
            target.write_bytes(("\r\n".join(output) + "\r\n").encode("utf-8"))
            configs += 1
            copied += 1
        elif suffix in KEEP_EXTENSIONS and suffix != ".ini":
            if any(part.lower() in {"logs", "log", "cache", "presets"} for part in relative.parts[:-1]):
                removed_files.append(str(file.relative_to(source)))
                continue
            target = target_dir / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(file, target)
            copied += 1
        else:
            removed_files.append(str(file.relative_to(source)))

if configs == 0:
    raise SystemExit("no plugin configs found")
if not (destination / "FuFuPlugin" / "FufuLauncher.UnlockerIsland.dll").is_file():
    raise SystemExit("main plugin binary missing after sanitization")
print(f"sanitized plugins: copied={copied} configs={configs} removedNonRuntimeFiles={len(removed_files)} strippedMetadataKeys={removed_keys}")
for item in removed_files:
    print(f"  removed {item}")
