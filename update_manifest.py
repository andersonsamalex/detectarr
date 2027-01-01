#!/usr/bin/env python3
"""Adds the version in dist/ to a Jellyfin plugin repository manifest.

usage: update_manifest.py DOWNLOAD_URL_PREFIX [PREVIOUS_MANIFEST]
Writes dist/manifest.json, newest version first.
"""
import hashlib
import json
import pathlib
import re
import sys

root = pathlib.Path(__file__).parent
prefix, previous = sys.argv[1].rstrip("/"), sys.argv[2:]
version = re.search(r"<Version>(.*?)</Version>", (root / "Directory.Build.props").read_text())[1]
meta = json.loads((root / f"dist/Detectarr_{version}/meta.json").read_text())
package = root / f"dist/detectarr_{version}.zip"
notes = re.search(rf"^## {re.escape(version)}\n(.*?)(?=^## |\Z)", (root / "CHANGELOG.md").read_text(), re.M | re.S)
if not notes:
    sys.exit(f"CHANGELOG.md has no section for {version}")

versions = json.loads(pathlib.Path(previous[0]).read_text())[0]["versions"] if previous else []
entry = {
    "version": version,
    "changelog": notes[1].strip(),
    "targetAbi": meta["targetAbi"],
    "sourceUrl": f"{prefix}/{package.name}",
    "checksum": hashlib.md5(package.read_bytes()).hexdigest(),  # the format demands MD5
    "timestamp": meta["timestamp"],
}
manifest = {key: meta[key] for key in ("guid", "name", "description", "overview", "owner", "category")}
manifest["imageUrl"] = "https://raw.githubusercontent.com/andersonsamalex/detectarr/main/images/plugin.png"
manifest["versions"] = [entry] + [v for v in versions if v["version"] != version]
(root / "dist/manifest.json").write_text(json.dumps([manifest], indent=2) + "\n")
(root / "dist/notes.md").write_text(entry["changelog"] + "\n")
