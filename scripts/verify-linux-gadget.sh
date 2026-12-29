#!/usr/bin/env bash
# Build on a Linux x64 test machine. No physical USB passthrough, host module load, or VM disk.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -s -m) == 'Linux x86_64' && $(id -u) != 0 ]] || { echo "Run as a regular Linux x64 user" >&2; exit 2; }
: "${GUEST_KERNEL_RELEASE:?set GUEST_KERNEL_RELEASE to a local Linux 6.8 release with matching headers}"
release=$GUEST_KERNEL_RELEASE
[[ $release =~ ^6\.8\.[a-zA-Z0-9.+_-]+$ ]] || exit 2
kernel=${GUEST_KERNEL_IMAGE:-/boot/vmlinuz-$release}
[[ -r "$kernel" ]] || { echo "Missing readable image for $release" >&2; exit 2; }
modules=/lib/modules/$release
dotnet_dir=$(dirname "$(readlink -f "$(command -v dotnet)")")
runtime=$(dotnet --list-runtimes | awk '$1=="Microsoft.NETCore.App" && $2 ~ /^11\.0\.[0-9]+$/ { print $2 }' | sort -V | tail -1)
[[ -n $runtime && -d $dotnet_dir/host/fxr/$runtime ]] || { echo "Missing .NET 11 runtime or hostfxr" >&2; exit 2; }
src=tests/UsbSharp.Linux.Tests
work=$(mktemp -d -t usbsharp-gadget.XXXXXXXX)
trap 'rm -rf -- "$work"' EXIT
root=$work/root
mkdir -p "$root"/{app,bin,dev,sys,proc,tmp,modules,lib64,lib/x86_64-linux-gnu,dotnet/host/fxr,dotnet/shared/Microsoft.NETCore.App}
# Build the upstream in-tree test controller against the guest ABI when it's not shipped.
if [[ -n ${DUMMY_HCD_KO:-} ]]; then
    cp "$DUMMY_HCD_KO" "$root/modules/dummy_hcd.ko"
else
    : "${DUMMY_HCD_SOURCE:?provide Linux v6.8 drivers/usb/gadget/udc/dummy_hcd.c}"
    cp "$DUMMY_HCD_SOURCE" "$work/dummy_hcd.c"
    (cd "$work"; echo '6892efeaca7d13e0f8ba172fac6b9607f9ac5c60de1a5f1812a57eb7998fd993  dummy_hcd.c' | sha256sum -c -)
    echo 'obj-m := dummy_hcd.o' > "$work/Makefile"
    make -s -C "$modules/build" M="$work" CC="${KERNEL_CC:-gcc-12}" modules
    cp "$work/dummy_hcd.ko" "$root/modules"
fi
cp "$modules/kernel/drivers/usb/gadget/"{udc/udc-core,legacy/raw_gadget}.ko "$root/modules"
for module in "$root"/modules/*.ko; do
    [[ $(modinfo -F vermagic "$module") == "$release "* ]] || { echo "Wrong guest kernel for $(basename "$module")" >&2; exit 2; }
done
dotnet build "$src/UsbSharp.Linux.Tests.csproj" -c Release -warnaserror --nologo
cp "$src/bin/Release/net11.0/"{UsbSharp.dll,UsbSharp.Linux.Tests.dll,UsbSharp.Linux.Tests.*json} "$root/app"
if [[ -n ${USB_SHARP_PACKAGE_CONSUMER:-} ]]; then
    cp "$USB_SHARP_PACKAGE_CONSUMER/"{UsbSharp.dll,UsbSharp.Portable.Contract.{dll,deps.json,runtimeconfig.json}} "$root/app"
    sha256sum "$root/app/UsbSharp.dll"
else
    dotnet build tests/UsbSharp.Portable.Contract/UsbSharp.Portable.Contract.csproj -f net11.0 -c Release -warnaserror --nologo
    cp tests/UsbSharp.Portable.Contract/bin/Release/net11.0/UsbSharp.Portable.Contract.{dll,deps.json,runtimeconfig.json} "$root/app"
fi
cc -Wall -Wextra -Werror -O2 -std=c11 -D_GNU_SOURCE "$src/gadget/interrupt.c" -o "$root/bin/interrupt-gadget"
cp "$dotnet_dir/dotnet" "$root/dotnet"
cp -r "$dotnet_dir/host/fxr/$runtime" "$root/dotnet/host/fxr/"
cp -r "$dotnet_dir/shared/Microsoft.NETCore.App/$runtime" "$root/dotnet/shared/Microsoft.NETCore.App/"
cp -L /lib64/ld-linux-x86-64.so.2 "$root/lib64"
cp -L /lib/x86_64-linux-gnu/{libc.so.6,libpthread.so.0,libm.so.6,libdl.so.2,librt.so.1,libstdc++.so.6,libgcc_s.so.1,libcap-ng.so.0,libz.so.1,libssl.so.3,libcrypto.so.3} "$root/lib/x86_64-linux-gnu"
cp /usr/bin/{setpriv,busybox} "$root/bin/"
for tool in sh mount chmod uname insmod seq cat sleep chown timeout poweroff; do ln -s busybox "$root/bin/$tool"; done
install -m 0755 "$src/gadget/init.sh" "$root/init"
(cd "$root"; sha256sum app/UsbSharp*.dll bin/interrupt-gadget)
(cd "$root"; find . -print0 | cpio -o --null --owner=0:0 -H newc --quiet > "$work/initramfs")
accel=tcg
if [[ -r /dev/kvm && -w /dev/kvm ]]; then accel=kvm; fi
echo "Launching guest: $release, $accel, runtime $runtime"
timeout 100 qemu-system-x86_64 -nodefaults -no-reboot -display none -monitor none -serial stdio \
    -machine "pc,accel=$accel" -cpu max -m 1024 -smp 2 -nic none \
    -kernel "$kernel" -initrd "$work/initramfs" \
    -append 'console=ttyS0 quiet loglevel=4 panic=1 rdinit=/init' | tee "$work/guest.log"
grep -qx 'PASS UsbSharp usbfs gadget guest' <(tr -d '\r' < "$work/guest.log")
