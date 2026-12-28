#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -s -m) == 'Linux x86_64' ]] || { echo 'usbfs verification requires Linux x86-64' >&2; exit 1; }
[[ $(id -u) != 0 ]] || { echo 'Run without root (permission test)' >&2; exit 1; }
work=$(mktemp -d)
trap 'rm -f "$work/abi" "$work/layout.json" "$work/board-ref"; rmdir "$work"' EXIT
cc -std=c11 -D_GNU_SOURCE -Wall -Wextra -Werror tests/UsbSharp.Linux.Tests/abi.c -o "$work/abi"
cc -std=c11 -D_GNU_SOURCE -Wall -Wextra -Werror tests/UsbSharp.Linux.Tests/board-urb-reference.c -o "$work/board-ref"
"$work/abi" | tee "$work/layout.json"
project=tests/UsbSharp.Linux.Tests/UsbSharp.Linux.Tests.csproj
dotnet build "$project" -c Release -warnaserror
dotnet run --project "$project" -c Release --no-build -- verify "$work/layout.json"
