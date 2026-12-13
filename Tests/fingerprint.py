"""Capture the source files used by the Windows simulation harness before building."""
import hashlib
import sys
from pathlib import Path

root = Path(__file__).resolve().parent.parent
output = Path(sys.argv[1]) / "sources.sha256"
files = {root / rel for rel in (
    "Packages/manifest.json", "Packages/packages-lock.json",
    "ProjectSettings/ProjectVersion.txt", "ProjectSettings/ProjectSettings.asset",
    "Assets/Build/DLS.unity",
)}
for directory in ("Assets/Scripts", "Assets/Editor"):
    files.update(p for p in (root / directory).rglob("*") if p.suffix in {".cs", ".asmdef", ".xml"})

with output.open("x", encoding="utf-8", newline="\n") as dest:
    for path in sorted(files):
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        dest.write(f"{digest}  {path.relative_to(root).as_posix()}\n")
