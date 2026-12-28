"""Run against one DM-USB2CANFD-S on Windows, or verify an existing JSONL offline."""
from hashlib import sha256
from itertools import permutations
from pathlib import Path
from statistics import median
import json
import subprocess
import sys
import tempfile
import zipfile


def cases():
    for group, order in enumerate(permutations("ABC"), 1):
        for label in order:
            yield group, label


def record(dotnet, callers, feed, target):
    with tempfile.TemporaryDirectory() as tmp, target.open("x", encoding="utf8") as out:
        for group, label in cases():
            directory = Path(tmp) / label
            directory.mkdir(exist_ok=True)
            tfm = "net11.0" if label == "C" else "net11.0-windows"
            version = "0.1.0-preview.5" if label == "A" else "0.2.0-preview.1"
            for suffix in ("dll", "runtimeconfig.json", "deps.json"):
                name = "Queries." + suffix
                (directory / name).write_bytes((callers / tfm / name).read_bytes())
            with zipfile.ZipFile(feed / f"UsbSharp.{version}.nupkg") as package:
                asset = tfm if label == "C" else tfm + "7.0"
                library = package.read(f"lib/{asset}/UsbSharp.dll")
            (directory / "UsbSharp.dll").write_bytes(library)
            app = directory / "Queries.dll"
            result = subprocess.run([dotnet, app, "6877"], check=True, stdout=subprocess.PIPE,
                                    timeout=45, text=True)
            warm, hot = map(json.loads, result.stdout.splitlines())
            row = dict(group=group, label=label, dll=sha256(library).hexdigest(),
                       caller=sha256(app.read_bytes()).hexdigest(), warm=warm, hot=hot)
            print(json.dumps(row), file=out, flush=True)
            print(group, label, round(hot["count"]/hot["seconds"]), flush=True)


def verify(target):
    if target.is_dir():
        checks = json.loads((target / "verification.json").read_text(encoding="utf8"))
        paths = [target / ("measurements" + ("" if i == 1 else f"-{i}") + ".jsonl") for i in range(1, 5)]
    else:
        checks, paths = None, [target]
    rows = []
    for path in paths:
        run = [json.loads(s) for s in path.read_text(encoding="utf8").splitlines()]
        if [(r["group"], r["label"]) for r in run] != list(cases()):
            raise ValueError("Missing or reordered cases")
        rows.extend(run)
    if checks:
        for name in ("net11.0", "net11.0-windows7.0"):
            digest = checks["sha256"][f"lib/{name}/UsbSharp.dll"]
            label = "C" if name == "net11.0" else "B"
            if any(r["dll"] != digest for r in rows if r["label"] == label):
                raise ValueError("Measurements and tested package differ")
            prefix = name.replace("windows7.0", "windows") + " "
            for key, lines in checks.items():
                if key.startswith(prefix) and not any(line.lower().startswith("usbsharp=" + digest) for line in lines):
                    raise ValueError(f"Consumer assembly mismatch: {key}")
    if len({r[k]["firmware"] for r in rows for k in ("warm", "hot")}) != 1:
        raise ValueError("Inconsistent firmware")
    if len({r["caller"] for r in rows if r["label"] != "C"}) != 1:
        raise ValueError("Changed Windows caller")
    if len({r["dll"] for r in rows}) != 3:
        raise ValueError("Expected three distinct assemblies")
    print("Hot queries", sum(r["hot"]["count"] for r in rows),
          "including warmup", sum(r[k]["count"] for r in rows for k in ("warm", "hot")))
    values = {}
    for label in "ABC":
        subset = [r for r in rows if r["label"] == label]
        if len({(r["caller"], r["dll"]) for r in subset}) != 1:
            raise ValueError("Changed binaries")
        series = []
        for row in subset:
            m = row["hot"]
            if row["warm"]["count"] != 4096 or m["count"] != 32768:
                raise ValueError("Invalid window")
            series.append((m["count"]/m["seconds"], m["cpuUs"]/m["count"],
                           m["bytes"]/m["count"], m["p99Us"]))
        values[label] = series
        print(label, "queries/s, CPU us/query, B/query, p99 us", *map(median, zip(*series)))
        if label != "A":
            delta = [(b[0]/a[0]*100-100, *(y-x for x, y in zip(a[1:], b[1:])))
                     for a, b in zip(values["A"], series)]
            print(label, "vs A: percent, CPU delta, bytes delta, p99 delta", *map(median, zip(*delta)))
            print("positive deltas", *(sum(x > 0 for x in column) for column in zip(*delta)))
            print("ranges", *((min(c), max(c)) for c in zip(*delta)))


if __name__ == "__main__":
    if len(sys.argv) == 5:
        record(sys.argv[1], *map(Path, sys.argv[2:]))
    elif len(sys.argv) != 2:
        raise SystemExit("run.py [dotnet caller-root package-feed] measurements.jsonl | run.py report-directory")
    verify(Path(sys.argv[-1]))
