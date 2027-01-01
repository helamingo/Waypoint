#!/usr/bin/env python3
"""Three-way merge for Waypoint's resx string catalogs by entry name.

Git merge driver (configured in .gitconfig for this clone and selected by .gitattributes):
    merge-resx.py %O %A %B %L %P
The result is written to %A. It can also be run by hand after resolving conflicts:
    python tools/merge-resx.py <base.resx> <ours.resx> <theirs.resx>

Entries are merged by their ``data/@name`` key, unioning both sides so Web-only strings and
upstream strings never produce conflict markers in the large sorted catalogs. An entry kept on
either side is kept (a key deleted upstream is not dropped while our side still has it). A key
changed on only one side takes that side; if both sides changed it differently, upstream (theirs)
wins and a note is printed to stderr. Entries are written sorted by key, matching
tools/add-translations.py.
"""
from __future__ import annotations

import copy
import sys
import xml.etree.ElementTree as ET


def parse(path: str) -> tuple[list[ET.Element], dict[str, ET.Element]]:
    root = ET.parse(path).getroot()
    headers: list[ET.Element] = []
    entries: dict[str, ET.Element] = {}
    for child in list(root):
        if child.tag == "data":
            name = child.attrib.get("name", "")
            if name:
                entries[name] = child
        else:
            headers.append(child)
    return headers, entries


def value_of(element: ET.Element | None) -> tuple[str | None, dict[str, str]] | None:
    if element is None:
        return None
    return (element.findtext("value"), dict(element.attrib))


def same(left: ET.Element | None, right: ET.Element | None) -> bool:
    return value_of(left) == value_of(right)


def main() -> int:
    if len(sys.argv) < 4:
        print(__doc__, file=sys.stderr)
        return 2
    base_path, ours_path, theirs_path = sys.argv[1:4]
    try:
        base_headers, base = parse(base_path)
        ours_headers, ours = parse(ours_path)
        theirs_headers, theirs = parse(theirs_path)
    except (ET.ParseError, OSError) as error:
        print(f"merge-resx: {error}", file=sys.stderr)
        return 1

    merged: dict[str, ET.Element] = {}
    for key in sorted(set(base) | set(ours) | set(theirs)):
        b, o, t = base.get(key), ours.get(key), theirs.get(key)
        if o is not None and t is not None:
            if same(o, t):
                chosen = o
            elif same(o, b):
                chosen = t
            elif same(t, b):
                chosen = o
            else:
                chosen = t
                print(f"merge-resx: both sides changed {key}; kept theirs", file=sys.stderr)
        else:
            chosen = o if o is not None else t
        if chosen is not None:
            merged[key] = copy.deepcopy(chosen)

    root = ET.Element("root")
    for header in ours_headers or base_headers or theirs_headers:
        root.append(copy.deepcopy(header))
    for key in sorted(merged):
        root.append(merged[key])
    tree = ET.ElementTree(root)
    ET.indent(tree, space="  ")
    with open(ours_path, "wb") as output:
        tree.write(output, encoding="utf-8", xml_declaration=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
