"""Offline heap statistics, baseline comparison and selected reference paths. Never attaches to a live PID."""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import subprocess


def analyze(tool, dump, commands, output):
    args = [tool, "analyze", str(dump)]
    for command in commands + ["exit"]:
        args.extend(["-c", command])
    result = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=900)
    text = result.stdout + result.stderr
    output.write_text(text, encoding="utf-8")
    if result.returncode or "Unrecognized command or argument" in text:
        raise RuntimeError(f"dotnet-dump failed ({result.returncode}); see {output}")
    return text


def statistics(text):
    result = {}
    in_statistics = False
    for line in text.splitlines():
        if line.strip() == "Statistics:":
            if in_statistics:
                break
            in_statistics = True
            continue
        if not in_statistics:
            continue
        if line.lstrip().startswith("Total "):
            break
        match = re.match(r"^\s*([0-9a-fA-F]+)\s+([\d,]+)\s+([\d,]+)\s+(.+?)\s*$", line)
        if match:
            count, size = (int(match[index].replace(",", "")) for index in (2, 3))
            entry = result.setdefault(match[4], {"count": 0, "shallow_bytes": 0})
            entry["count"] += count
            entry["shallow_bytes"] += size
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dump", type=Path)
    parser.add_argument("--baseline", type=Path)
    parser.add_argument("--tool", default="dotnet-dump")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--type", dest="type_name", help="Optional partial type name: list object addresses for subsequent --object inspection.")
    parser.add_argument("--object", dest="address", help="Optional hex object address: dump fields and root paths.")
    args = parser.parse_args()
    if args.dump.suffix.lower() != ".dmp" or not args.dump.is_file():
        parser.error("Expected an existing .dmp file, not a PID or .gcdump.")
    if args.address and not re.fullmatch(r"(?:0x)?[0-9a-fA-F]+", args.address):
        parser.error("--object must be a hexadecimal address.")
    if args.type_name and not re.fullmatch(r"[a-zA-Z0-9_.+`<>\[\],]+", args.type_name):
        parser.error("--type must be a partial type name without spaces or commands.")
    output = args.output or args.dump.parent / ("analysis-" + datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ"))
    output.mkdir(mode=0o700, parents=True, exist_ok=True)
    commands = ["dumpheap -stat", "eeheap -gc", "gchandles", "finalizequeue"]
    text = analyze(args.tool, args.dump.resolve(), commands, output / "heap.txt")
    rows = statistics(text)
    if not rows:
        raise RuntimeError("No heap statistics parsed; inspect heap.txt for SOS/runtime compatibility errors.")
    report = {"dump": str(args.dump.resolve()), "utc": datetime.now(timezone.utc).isoformat(),
              "note": "shallow_bytes is per-type object storage, not retained ownership. Free is fragmentation, not live objects.",
              "types": sorted((dict(type=name, **values) for name, values in rows.items()), key=lambda row: row["shallow_bytes"], reverse=True)}
    if args.baseline:
        baseline = statistics(analyze(args.tool, args.baseline.resolve(), ["dumpheap -stat"], output / "baseline.txt"))
        if not baseline:
            raise RuntimeError("No baseline heap statistics parsed; inspect baseline.txt.")
        report["growth"] = sorted(({
            "type": name,
            "count_delta": rows.get(name, {}).get("count", 0) - baseline.get(name, {}).get("count", 0),
            "shallow_bytes_delta": rows.get(name, {}).get("shallow_bytes", 0) - baseline.get(name, {}).get("shallow_bytes", 0),
        } for name in rows.keys() | baseline.keys()), key=lambda row: row["shallow_bytes_delta"], reverse=True)
    detail_commands = []
    if args.type_name:
        detail_commands.append("dumpheap -type " + args.type_name + " -short")
    if args.address:
        detail_commands.extend(["dumpobj " + args.address, "gcroot " + args.address])
    if detail_commands:
        analyze(args.tool, args.dump.resolve(), detail_commands, output / "roots.txt")
    (output / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    for row in report["types"][:25]:
        print(f'{row["shallow_bytes"]:>14,} bytes {row["count"]:>10,} objects  {row["type"]}')
    print("Saved:", output / "report.json")


if __name__ == "__main__":
    main()
