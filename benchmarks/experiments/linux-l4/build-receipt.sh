#!/usr/bin/env bash
# Run with the experiment commits available locally. Does not access the board.
set -euo pipefail
cd "$(dirname "$0")"
root=$(git rev-parse --show-toplevel)
out=$PWD
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
for rev in 6ac4f91 3e0d3ff; do
    src="$work/$rev"
    mkdir "$src"
    git -C "$root" archive "$rev" -- global.json LICENSE docs/公开API.md src/UsbSharp/UsbSharp \
        src/UsbSharp.Linux benchmarks/experiments/linux-l4 benchmarks/experiments/linux-l4-cancel |
        tar -x -C "$src"
    (
        cd "$src/benchmarks/experiments/linux-l4"
        for kind in main drain profile; do
            project=LinuxPerf.csproj
            profile=false
            if [[ $kind == profile ]]; then profile=true; fi
            if [[ $kind == drain ]]; then project=../linux-l4-cancel/Drain.csproj; fi
            dotnet build "$project" -c Release --no-incremental -warnaserror -p:LinuxConsumerStudy=true \
                -p:ThreadProfile="$profile" -o "$src/build/$kind"
            cmp "$src/build/main/UsbSharp.dll" "$src/build/$kind/UsbSharp.dll"
        done
    )
done
python3 -B - "$work" <<'PY'
from pathlib import Path
import sys
import receipt_study, receipt_followup
root = Path(sys.argv[1])
receipt_study.setup(root/'6ac4f91/build')
receipt_followup.setup(root/'3e0d3ff/build', 'receipt-main/R')
PY
