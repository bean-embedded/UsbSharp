#!/bin/sh
# This is PID 1 of the disposable guest. Never manipulate USB on the VM host.
set -eu
[ "$$" -eq 1 ] || exit 2
export PATH=/bin
trap 'echo "GUEST FAILED"; poweroff -f' EXIT
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t devtmpfs devtmpfs /dev
mount -t tmpfs tmpfs /tmp
chmod 1777 /tmp
echo "GUEST kernel $(uname -r)"
insmod /modules/udc-core.ko
insmod /modules/dummy_hcd.ko
insmod /modules/raw_gadget.ko
[ -c /dev/raw-gadget ]
/bin/interrupt-gadget &
gadget=$!
# Only the device created here receives test access.
node=
for i in $(seq 1 120); do
    for p in /sys/bus/usb/devices/*; do
        [ -r "$p/idVendor" ] && [ "$(cat "$p/idVendor")" = f055 ] || continue
        [ "$(cat "$p/idProduct")" = 1102 ] || continue
        [ -d "$p:1.0" ] || continue
        node=$(printf '/dev/bus/usb/%03d/%03d' "$(cat "$p/busnum")" "$(cat "$p/devnum")")
        [ -c "$node" ] && break 2
    done
    kill -0 "$gadget"
    sleep 0.05
done
[ -n "$node" ] && [ -c "$node" ]
echo "GUEST usbfs=$node speed=$(cat "$p/speed")"
chown 1000:1000 "$node"
chmod 0600 "$node"
export HOME=/tmp DOTNET_ROOT=/dotnet DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 DOTNET_EnableDiagnostics=0
timeout 45 /bin/setpriv --reuid=1000 --regid=1000 --clear-groups /dotnet/dotnet /app/UsbSharp.Linux.Tests.dll gadget-l2
timeout 15 /bin/setpriv --reuid=1000 --regid=1000 --clear-groups /dotnet/dotnet /app/UsbSharp.Portable.Contract.dll gadget
kill -0 "$gadget"
echo 'PASS UsbSharp usbfs gadget guest'
trap - EXIT
poweroff -f
