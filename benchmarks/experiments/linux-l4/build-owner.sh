#!/usr/bin/env bash
# Build as a regular user in a clean Linux x86-64 checkout. No device access.
set -euo pipefail
cd "$(dirname "$0")"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
for kind in main profile drain; do
    test ! -e "owner-$kind" || { echo "Output already exists: owner-$kind" >&2; exit 1; }
    project=LinuxPerf.csproj
    profile=false
    if [[ $kind == profile ]]; then profile=true; fi
    if [[ $kind == drain ]]; then project=../linux-l4-cancel/Drain.csproj; fi
    dotnet build "$project" -c Release --no-incremental -warnaserror -p:LinuxConsumerStudy=true \
        -p:ThreadProfile="$profile" -o "$work/$kind"
    cmp "$work/main/UsbSharp.dll" "$work/$kind/UsbSharp.dll"
done
cc -std=c11 -D_GNU_SOURCE -O2 -Wall -Wextra -Werror native.c -o usbfs
cc -std=c11 -D_GNU_SOURCE -O2 -Wall -Wextra -Werror -DVIA_LIBUSB \
    -I"${LIBUSB_INCLUDE:-/usr/include/libusb-1.0}" native.c -l:libusb-1.0.so.0 -o libusb
python3 -B -c 'from owner_study import setup; import sys; setup(sys.argv[1])' "$work"
