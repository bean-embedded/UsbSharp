#!/usr/bin/env bash
# Run in a separate checkout containing both experiment commits and the local L3 package feed.
set -euo pipefail
cd "$(dirname "$0")"
repo=$(git rev-parse --show-toplevel)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir direct dcpu
feed="$repo/artifacts/packages"
for revision in 6d601e6 3838b34; do
    mkdir "$work/$revision"
    git -C "$repo" archive "$revision" -- global.json LICENSE docs/公开API.md src/UsbSharp/UsbSharp src/UsbSharp.Linux |
        tar -x -C "$work/$revision"
    (cd "$work/$revision" && dotnet build src/UsbSharp/UsbSharp/UsbSharp.csproj \
        -f net11.0 -c Release -o "$work/lib-$revision" -warnaserror)
done
dotnet build LinuxPerf.csproj -c Release -warnaserror -o "$work/caller" -p:RestoreSources="$feed"
dotnet build LinuxPerf.csproj -c Release -warnaserror -o "$work/cpu" -p:DefineConstants=THREAD_PROFILE -p:RestoreSources="$feed"
dotnet build ../linux-l4-cancel/Drain.csproj -c Release -warnaserror -o "$work/caller" -p:RestoreSources="$feed"
for label in A Q D; do
    out="direct/$label"
    mkdir "$out"
    cp "$work/caller/"{LinuxPerf,Drain}.{dll,runtimeconfig.json,deps.json} "$out/"
    revision=3838b34
    if [[ $label == A ]]; then revision=6d601e6; fi
    cp "$work/lib-$revision/UsbSharp.dll" "$out/"
    if [[ $label != A ]]; then
        mkdir "dcpu/$label"
        cp "$work/cpu/"LinuxPerf.{dll,runtimeconfig.json,deps.json} "dcpu/$label/"
        cp "$out/UsbSharp.dll" "dcpu/$label/"
    fi
done
python3 -B - <<'PY'
import json
from pathlib import Path
from direct_study import SWITCH
for directory in ['direct/D', 'dcpu/D']:
    for path in Path(directory).glob('*.runtimeconfig.json'):
        cfg = json.loads(path.read_bytes())
        cfg['runtimeOptions']['configProperties'][SWITCH] = True
        path.write_text(json.dumps(cfg))
PY
# The original host in bin/Release is checked by direct_study.py.
dotnet build LinuxPerf.csproj -c Release -warnaserror -p:RestoreSources="$feed"
