#!/usr/bin/env python3
"""OFFLINE ONLY. Extract the Haltech NSP settings catalog from a `.hdef` (the firmware
definition file) into normalized JSON.

Purpose: our read-only MCP reader must not depend on NSP.dll and WinForms. The catalog
is extracted once, offline (on a dev machine with NSP installed), and the result (JSON)
is kept with the project as data. This changes nothing about the RE rights: the script
only reads files the NSP owner already has.

How it works (details: docs/protocol/02-data-model.md §1):
    <product>_<ver> - Release.hdef
        -> HEPS wrapper (AES-CBC, key from NSP: M.a())   [we do the nspx dump]
        -> zip: structure.xml  (UTF-16 XML — the catalog itself)
    default values live separately (_data_init.dxml -> _map), not included here

Input: path to a .hdef. Output: catalog JSON + a summary on stderr.

    python tools/extract_nsp_catalog.py --hdef "C:\\ProgramData\\Haltech\\Nexus\\Definitions\\Elite1500_3.13.4 - Release.hdef" --out re/cache/elite1500_3_13_4.json
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REGION_BY_COMMAND = {33: "calib", 35: "live"}
# catalog elements we treat as "values"
KIND_SETTING, KIND_OBJECT = "setting", "object"


def log(msg: str) -> None:
    print(msg, file=sys.stderr)


# --------------------------------------------------------------------------------------
# 1. structure.xml from the .hdef (via nspx — the key/crypto lives in NSP.dll)
# --------------------------------------------------------------------------------------
def structure_xml(hdef: Path, nspx: Path, workdir: Path) -> Path:
    out = workdir / (hdef.stem.replace(" ", "_") + ".structure.xml")
    if out.exists() and out.stat().st_mtime > hdef.stat().st_mtime:
        log(f"structure.xml already present: {out}")
        return out
    workdir.mkdir(parents=True, exist_ok=True)
    log(f"nspx catalog -> {out}")
    subprocess.run([str(nspx), "catalog", str(hdef), str(out)], check=True)
    return out


# --------------------------------------------------------------------------------------
# 2. Catalog parsing
# --------------------------------------------------------------------------------------
def parse_bool(v):
    return str(v).strip().lower() in ("1", "true", "yes")


def parse_dims(v):
    if not v:
        return None
    nums = re.findall(r"-?\d+", v)
    if not nums:
        return None
    d = tuple(int(x) for x in nums)
    while len(d) < 3:
        d = (1,) + d
    return {"slice": d[0], "row": d[1], "col": d[2]}


def setting_type(t):
    """Catalog `Type` = bit width with sign: |Type|/8 bytes, sign from the sign bit.
    Rationale: re\\nsp-src\\A\\N.cs:51-77 reads 1/2/4 bytes with a signed flag.
    """
    if t is None:
        return None
    size = abs(t) // 8
    if size not in (1, 2, 4):
        return None
    return {"bytes": size, "signed": t < 0}


def props_of(el):
    """<P .../> -> dict by name; values = the element's full attributes (+ text)."""
    out = {}
    for p in el.findall("P"):
        name = p.get("name")
        if not name:
            continue
        item = dict(p.attrib)
        if p.text and "val" not in item:
            item["val"] = p.text
        if name in out:
            prev = out[name]
            if not isinstance(prev, list):
                prev = [prev]
                out[name] = prev
            prev.append(item)
        else:
            out[name] = item
    return out


def first(props, name, cast=None):
    p = props.get(name)
    if p is None:
        return None
    if isinstance(p, list):
        p = p[0]
    val = p.get("val")
    if val is None or cast is None:
        return val
    try:
        return cast(val)
    except (TypeError, ValueError):
        return None


def list_items(props):
    """ListItem_* -> {value: label}; one element may carry several ListItem entries."""
    items = {}
    for name, p in props.items():
        if not name.startswith("ListItem_"):
            continue
        for one in (p if isinstance(p, list) else [p]):
            v, t = one.get("val"), None
            # _text may sit on the <P> itself (val/text) or in the _text attribute
            t = t or (one.get("_text") if isinstance(one, dict) else None)
            if v is None:
                continue
            items.setdefault(str(v), t if t else name[len("ListItem_"):])
    return items


def walk(el, path, out, meta):
    kind = KIND_SETTING if el.tag == "S" else (KIND_OBJECT if el.tag == "O" else None)
    props = props_of(el) if kind else {}
    if kind == KIND_SETTING:
        type_info = setting_type(first(props, "Type", int))
        dims = parse_dims(first(props, "Dimensions"))
        is_table = dims is not None and (dims["slice"], dims["row"], dims["col"]) != (1, 1, 1)
        unit = first(props, "UnitType")
        addr = int(el.get("addr"), 10) if el.get("addr") not in (None, "") else None
        prop_id = first(props, "id", int)
        el_id = int(el.get("id")) if el.get("id") not in (None, "") else None
        rec = {
            # `or` would drop a legitimate id 0 — compare against None instead
            "id": prop_id if prop_id is not None else el_id,
            "name": el.get("name") or first(props, "Name"),
            "longName": first(props, "LongName"),
            "shortName": first(props, "ShortName"),
            "description": first(props, "Description"),
            "menu": path[0] if path else None,
            "path": path,
            "region": region_for(addr),
            "addr": addr,
            "type": type_info,
            "dims": dims,
            "isTable": bool(is_table),
            "global": parse_bool(first(props, "Global")),
            "unitType": int(unit) if unit not in (None, "") else None,
            "min": first(props, "Min", float),
            "max": first(props, "Max", float),
            "enum": list_items(props) or None,
            "attrs": {
                k: (v.get("val") if not isinstance(v, list) else "|".join(str(x.get("val")) for x in v))
                for k, v in props.items()
                if k
                in (
                    "ObjectId",
                    "AccessProperties",
                    "VisibleDimensions",
                    "Decimals",
                    "Precision",
                    "Increment",
                    "DecimalPlaces",
                    "AxisX",
                    "AxisY",
                    "AxisZ",
                    "XAxis",
                    "YAxis",
                    "Units",
                )
            }
            or None,
        }
        if rec["id"] is None:
            # synthetic ids must be unique (negative — real ids are >= 0), otherwise
            # two id-less elements collide and FindById only ever sees the first
            rec["id"] = meta["next_id"]
            meta["next_id"] -= 1
        out["settings"].append(rec)
    elif kind == KIND_OBJECT:
        out["settings"].append(
            {
                "id": int(el.get("id"), 10) if el.get("id") not in (None, "") else None,
                "name": el.get("name"),
                "kind": KIND_OBJECT,
                "menu": path[0] if path else None,
                "path": path,
                "objectId": first(props, "ObjectId"),
                "longName": first(props, "LongName"),
                "region": None,
                "addr": None,
                "type": None,
                "dims": None,
                "isTable": False,
                "global": False,
                "unitType": None,
                "min": None,
                "max": None,
                "enum": list_items(props) or None,
                "attrs": None,
            }
        )
    for child in el:
        if child.tag in ("S", "O"):
            walk(child, path, out, meta)
        elif child.tag in ("M", "MenuNode"):
            walk(child, path + [child.get("name") or "?"], out, meta)
        else:
            # containers with no meaning of their own: Framework, Settings, MenuTree, FrameworkMetaData...
            walk(child, path, out, meta)


def region_for(addr):
    """[HW 2026-10-26, Elite 1500 fw 3.13.4] Verified on hardware: the hdef carries NO
    region attribute — the window is chosen by the address itself. addr < 32768 → cmd-33
    image (0x1400): calibration tables AND every live output (RPM@872, BAT_V@204,
    TEMPERATURE@12348...). addr >= 32768 → cmd-35 image (0x20000): live settings/scratch,
    static at KOER."""
    if addr is None:
        return None
    return "live" if addr >= 32768 else "calib"


def build_catalog(xml_path: Path, hdef_path: Path) -> dict:
    log(f"parsing {xml_path.name} ({xml_path.stat().st_size/1e6:.1f} MB)")
    root = ET.parse(xml_path).getroot()
    out = {"settings": []}
    walk(root, [], out, {"next_id": -1})
    settings = out["settings"]
    log(f"records found: {len(settings)}")
    return {
        "format": "haltech-nsp-catalog/1",
        "source": hdef_path.name,
        "product": int(root.get("product")) if root.get("product") else None,
        "variant": root.get("variant"),
        "frameworkVersion": root.get("version"),
        "notes": "region: calib=cmd33(0x1400) live=cmd35(0x20000); addr = offset inside the region; "
                 "verified on hardware 2026-10-26: live outputs live in the calib window (RPM@872=0, BAT_V@204=12199)",
        "settings": settings,
    }


# --------------------------------------------------------------------------------------
# 3. Units (unit type -> scale/unit names). Source is NOT the .hdef but the conversion
#    table inside NSP.dll; we read it via the nspx unit dump (re/nspx ... nspx units).
# --------------------------------------------------------------------------------------
def load_units(nspx: Path) -> tuple[list, "str | None"]:
    """Returns (units, failure note); the note is None on success. A catalog with
    empty units still decodes — but every value becomes a raw integer — so the
    degradation must be visible in the artifact itself (unitsStatus)."""
    try:
        proc = subprocess.run(
            [str(nspx), "units"], check=True, capture_output=True, text=True
        )
    except (OSError, subprocess.CalledProcessError) as exc:
        log(f"WARNING: units dump failed ({exc}); writing units: []")
        return [], f"units dump failed: {exc}"
    line = (proc.stdout or "").strip().splitlines()
    if not line:
        log("WARNING: units dump produced no output; writing units: []")
        return [], "units dump produced no output"
    try:
        return json.loads(line[-1]), None
    except json.JSONDecodeError:
        log("WARNING: units output is not JSON; writing units: []")
        return [], "units output is not JSON"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--hdef", required=True, help="path to the .hdef (or an already-extracted .xml)")
    ap.add_argument("--out", required=True, help="where to write the JSON")
    ap.add_argument("--nspx", default="re/nspx/bin/Release/net9.0/win-x86/nspx.exe")
    ap.add_argument("--workdir", default="re/cache/xml")
    ap.add_argument("--no-units", action="store_true")
    args = ap.parse_args()

    src = Path(args.hdef)
    nspx = Path(args.nspx)
    if src.suffix.lower() == ".xml":
        xml_path = src
    elif nspx.exists():
        xml_path = structure_xml(src, nspx, Path(args.workdir))
    else:
        # the nspx sources ship but its exe must be built once — say what to do
        raise SystemExit(
            f"nspx not found at {nspx} — build it first: dotnet build re\\nspx -c Release "
            "(needs .NET SDK + Haltech NSP), or pass --nspx, or hand an "
            "already-extracted .xml via --hdef")

    cat = build_catalog(xml_path, src)
    if args.no_units:
        cat["units"] = []
        cat["unitsStatus"] = "skipped (--no-units)"
    elif not nspx.exists():
        cat["units"] = []
        cat["unitsStatus"] = f"nspx not found: {nspx} — build it (dotnet build re\\nspx -c Release) or pass --nspx"
        log(f"WARNING: {cat['unitsStatus']}")
    else:
        cat["units"], unitsNote = load_units(nspx)
        cat["unitsStatus"] = unitsNote or "ok"

    dst = Path(args.out)
    dst.parent.mkdir(parents=True, exist_ok=True)
    dst.write_text(json.dumps(cat, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    log(f"wrote {dst} ({dst.stat().st_size/1024:.0f} KB)")
    log(f"product={cat['product']} version={cat['frameworkVersion']} settings={len(cat['settings'])} units={len(cat['units'])}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
