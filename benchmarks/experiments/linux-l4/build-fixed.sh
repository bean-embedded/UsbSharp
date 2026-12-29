#!/usr/bin/env bash
# Linux x64. All variants in a study must share one pair of caller and library DLLs.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
for variant in fixed fixed-cpu fixed-drain; do
    test ! -e "$variant" || { echo "Output already exists: $variant" >&2; exit 1; }
    project=LinuxPerf.csproj
    profile=false
    if [[ $variant == fixed-cpu ]]; then profile=true; fi
    if [[ $variant == fixed-drain ]]; then project=../linux-l4-cancel/Drain.csproj; fi
    dotnet build "$project" -c Release --no-incremental -warnaserror -p:LinuxConsumerStudy=true \
        -p:ThreadProfile="$profile" -o "$work/$variant"
    python3 -B - "$work/$variant" "$variant" <<'PY'
import sys
from fixed_study import prepare, binaries
prepare(*sys.argv[1:])
print(binaries(sys.argv[2]))
PY
done
cmp fixed/A/UsbSharp.dll fixed-cpu/A/UsbSharp.dll
cmp fixed/A/UsbSharp.dll fixed-drain/A/UsbSharp.dll
