#!/usr/bin/env bash
# Run from a checkout containing the experiment commits. No board access.
set -euo pipefail
cd "$(dirname "$0")"
repo=$(git rev-parse --show-toplevel)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
out=$PWD/q
caller=$PWD/bin/Release/net11.0
test -f "$caller/LinuxPerf.dll"
mkdir "$out"
cd "$repo"
git archive 1d83452 -- global.json LICENSE docs/公开API.md src/UsbSharp/UsbSharp src/UsbSharp.Linux |
    tar -x -C "$work"
queue=src/UsbSharp.Linux/UsbfsUrbQueue.cs
for label in A B C D; do
    case "$label" in
        A) revision=41c2db6 ;;
        B) revision=4937872 ;;
        C|D) revision=1d83452 ;;
    esac
    git show "$revision:$queue" > "$work/$queue"
    if [[ $label == C ]]; then
        python3 - "$work/$queue" <<'PY'
from pathlib import Path
import sys
path = Path(sys.argv[1])
source = path.read_bytes()
combined = b'if (queued.Count == 0) port.Wake();'
if source.count(combined) != 1:
    raise ValueError('expected one ordinary submission wake')
path.write_bytes(source.replace(combined, b'port.Wake();'))
PY
    fi
    (
        cd "$work"
        dotnet build src/UsbSharp/UsbSharp/UsbSharp.csproj -f net11.0 -c Release \
            -o "$out/$label" -warnaserror --no-incremental
    )
    cp "$caller"/LinuxPerf.{dll,runtimeconfig.json,deps.json} "$out/$label/"
    sha256sum "$out/$label/UsbSharp.dll"
done
