"""Build the sibling firmware website and package only the three USB tools."""
from pathlib import Path
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
repo = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else root.parent / "trail-mate"
site = repo / "site"
files = {"center-usb.js": root / "scripts/center-usb.js"}
for tool in ("device", "tracks", "geocaching"):
    subprocess.run(["node", f"build-{tool}.mjs"], cwd=site, check=True)
    page = site / tool
    files[f"{tool}/index.html"] = page / "index.html"
    for path in (page / "dist").glob("*"):
        if path.is_file() and path.suffix != ".map":
            files[path.relative_to(site).as_posix()] = path
for pattern in ("geocaching/data/*", "geocaching/network.json", "geocaching/licenses/*",
                "i18n/*.js", "licenses/*", "THIRD_PARTY.md"):
    for path in site.glob(pattern):
        if path.is_file():
            files[path.relative_to(site).as_posix()] = path
for path in [repo / "LICENSE", *(repo / "LICENSES").glob("*.txt")]:
    files[path.relative_to(repo).as_posix()] = path
revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip()
with ZipFile(root / "src/TrailMateCenter.App/Resources/HostLink.zip", "w") as archive:
    archive.writestr(ZipInfo("revision.txt"), revision)
    for name, path in sorted(files.items()):
        data = path.read_bytes()
        if name.endswith("/index.html"):
            if b"<head>" not in data:
                raise ValueError(f"Missing page head in {name}")
            data = data.replace(b"<head>", b'<head><script src="../center-usb.js"></script>', 1)
        archive.writestr(ZipInfo(name), data, compress_type=ZIP_DEFLATED)
