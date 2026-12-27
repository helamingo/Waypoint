"""Check L.Text("...") sources in Razor pages (.razor/.cshtml) against every translation catalog.

tools/missing-translations.py scans .cs/.xaml/.axaml; Razor markup is compiled from .razor and .cshtml, so this
companion check keeps visible page text covered too. Exits 1 when a literal lacks an entry in any catalog.
"""
import ast
import hashlib
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
RESOURCES = ROOT / "src/Launcher.Core/Resources"
CALL = re.compile(r'L\.Text\(\s*("(?:\\.|[^"\\])*")', re.S)


def key_of(source):
    return "Text_" + hashlib.sha256(source.replace("\r\n", "\n").encode("utf-8")).hexdigest()[:12]


def keys(name):
    return {d.attrib["name"] for d in ET.parse(RESOURCES / name).getroot().findall("data")}


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    catalogs = {name: keys(name) for name in ("Strings.resx", "Strings.ru.resx", "Strings.zh-CN.resx")}
    missing = []
    for pattern in ("src/Waypoint.Web/**/*.razor", "src/Waypoint.Web/**/*.cshtml"):
        for path in ROOT.glob(pattern):
            text = path.read_text(encoding="utf-8-sig")
            for match in CALL.finditer(text):
                raw = match.group(1)
                try:
                    source = ast.literal_eval(raw)
                except (SyntaxError, ValueError):
                    print(f"{path.relative_to(ROOT)}: cannot parse {raw}")
                    missing.append(raw)
                    continue
                key = key_of(source)
                lacking = [name for name, known in catalogs.items() if key not in known]
                if lacking:
                    print(f"{path.relative_to(ROOT)}: {source!r} lacks {', '.join(lacking)}")
                    missing.append(source)
    if missing:
        print(f"{len(missing)} Razor string(s) missing from a catalog.")
        return 1
    print("Razor L.Text sources all have catalog entries.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
