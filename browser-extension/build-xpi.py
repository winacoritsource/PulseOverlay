"""Build an installable Firefox .xpi (and Chrome .zip) package for PulseOverlay Bridge."""

from __future__ import annotations

import json
import os
from pathlib import Path
import sys
import zipfile

EXT_DIR = Path(__file__).resolve().parent
OUT_XPI = EXT_DIR / "pulseoverlay.xpi"
OUT_ZIP = EXT_DIR / "pulseoverlay-chrome.zip"

EXCLUDE_DIRS = {"__pycache__", ".git", ".vscode"}
EXCLUDE_FILES = {
    "manifest.chrome.json",
    "switch-browser.ps1",
    "build-xpi.py",
    "build-xpi.bat",
    "pulseoverlay.xpi",
    "pulseoverlay.xpi.tmp",
    "pulseoverlay-chrome.zip",
    "pulseoverlay-chrome.zip.tmp",
    "README.md",
    ".DS_Store",
    "Thumbs.db",
}
EXCLUDE_EXTS = {".pyc", ".pyo", ".xpi", ".zip", ".tmp"}


def collect_manifest_assets(manifest: dict) -> list[str]:
    assets: list[str] = []
    for path in (manifest.get("icons") or {}).values():
        assets.append(path)
    action = manifest.get("action") or {}
    if action.get("default_popup"):
        assets.append(action["default_popup"])
    for path in (action.get("default_icon") or {}).values():
        assets.append(path)
    bg = manifest.get("background") or {}
    for s in bg.get("scripts") or []:
        assets.append(s)
    if bg.get("service_worker"):
        assets.append(bg["service_worker"])
    for cs in manifest.get("content_scripts") or []:
        assets.extend(cs.get("js") or [])
        assets.extend(cs.get("css") or [])
    return assets


def should_include(rel_path: Path) -> bool:
    if any(part in EXCLUDE_DIRS for part in rel_path.parts):
        return False
    if rel_path.name in EXCLUDE_FILES:
        return False
    if rel_path.suffix.lower() in EXCLUDE_EXTS:
        return False
    return True


def pack_archive(out_path: Path, manifest_override: Path | None = None) -> tuple[Path, list[str]]:
    manifest_path = manifest_override or (EXT_DIR / "manifest.json")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    if manifest_override is None:
        gecko_id = ((manifest.get("browser_specific_settings") or {}).get("gecko") or {}).get("id")
        if not gecko_id:
            raise ValueError("manifest.json must define browser_specific_settings.gecko.id for Firefox .xpi")
        if (manifest.get("background") or {}).get("service_worker"):
            raise ValueError("manifest.json is currently targeting Chrome; switch to Firefox first.")

    included: list[str] = []
    tmp_path = out_path.with_suffix(out_path.suffix + ".tmp")

    with zipfile.ZipFile(tmp_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for file_path in sorted(EXT_DIR.rglob("*")):
            if not file_path.is_file():
                continue
            rel = file_path.relative_to(EXT_DIR)
            if not should_include(rel):
                continue
            if manifest_override is not None and rel.as_posix() == "manifest.json":
                continue
            arcname = rel.as_posix()
            zf.write(file_path, arcname)
            included.append(arcname)

        if manifest_override is not None:
            zf.write(manifest_override, "manifest.json")
            included.append("manifest.json")

    missing = [p for p in collect_manifest_assets(manifest) if p not in set(included)]
    if missing:
        tmp_path.unlink(missing_ok=True)
        raise FileNotFoundError(f"Missing assets referenced in manifest: {missing}")

    with zipfile.ZipFile(tmp_path, "r") as zf:
        bad = zf.testzip()
        if bad is not None:
            tmp_path.unlink(missing_ok=True)
            raise zipfile.BadZipFile(f"Corrupt ZIP entry: {bad}")

    os.replace(tmp_path, out_path)
    return out_path, sorted(included)


if __name__ == "__main__":
    try:
        xpi_file, xpi_files = pack_archive(OUT_XPI)
        print(f"[OK] Built {xpi_file.name} ({xpi_file.stat().st_size / 1024:.1f} KB): {', '.join(xpi_files)}")
        chrome_manifest = EXT_DIR / "manifest.chrome.json"
        if chrome_manifest.is_file():
            zip_file, zip_files = pack_archive(OUT_ZIP, manifest_override=chrome_manifest)
            print(f"[OK] Built {zip_file.name} ({zip_file.stat().st_size / 1024:.1f} KB): {', '.join(zip_files)}")
    except Exception as exc:
        print(f"[ERROR] {exc}", file=sys.stderr)
        sys.exit(1)
