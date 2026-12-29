#!/usr/bin/env bash
# Isolated NuGet consumer. No project references or fallback feeds in the test copy.
set -euo pipefail
cd "$(dirname "$0")/.."
testroot=$(mktemp -d -t usbsharp-package.XXXXXXXX)
trap 'rm -rf -- "$testroot"' EXIT
mkdir -p "$testroot"/{app,feed}
cp global.json "$testroot"
cp tests/UsbSharp.Portable.Contract/*.cs "$testroot/app/"
cp samples/UsbSharp.Console/Usb2CanFdProtocol.cs "$testroot/app/"
cat > "$testroot/app/UsbSharp.Portable.Contract.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="UsbSharp" Version="[0.2.0-preview.1]" /></ItemGroup>
</Project>
PROJECT
cat > "$testroot/NuGet.Config" <<'CONFIG'
<configuration>
  <packageSources><clear/><add key="local" value="feed"/></packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
</configuration>
CONFIG
dotnet pack src/UsbSharp/UsbSharp/UsbSharp.csproj -c Release -o "$testroot/feed" --nologo -warnaserror \
    -p:EnablePackageValidation=true
(
    cd "$testroot/app"
    dotnet restore --configfile ../NuGet.Config --packages "$testroot/cache" --nologo
    dotnet build --no-restore -c Release -warnaserror --nologo
    python3 - <<'PY'
from pathlib import Path
import json, zipfile
assets = json.loads(Path('obj/project.assets.json').read_bytes())
if len(assets['targets']) != 2 or any(lib['type'] != 'package' for lib in assets['libraries'].values()):
    raise ValueError('Expected two targets restored exclusively from packages')
with zipfile.ZipFile('../feed/UsbSharp.0.2.0-preview.1.nupkg') as package:
    dlls = [name for name in package.namelist() if name.endswith(('.dll', '.so'))]
    if sorted(dlls) != ['lib/net11.0-windows7.0/UsbSharp.dll', 'lib/net11.0/UsbSharp.dll']:
        raise ValueError(dlls)
    for name in dlls:
        target = name.split('/')[1].replace('-windows7.0', '-windows')
        if package.read(name) != (Path('bin/Release') / target / 'UsbSharp.dll').read_bytes():
            raise ValueError('Wrong runtime asset for ' + target)
        if b'UsbDiscovery.Find' not in package.read(name[:-3]+'xml'):
            raise ValueError('Missing portable discovery XML')
        print('Verified package asset', name)
PY
    dotnet bin/Release/net11.0/UsbSharp.Portable.Contract.dll list
)
mkdir -p artifacts/packages
cp "$testroot/feed/UsbSharp.0.2.0-preview.1.nupkg" artifacts/packages/
for tfm in net11.0 net11.0-windows; do
    out="artifacts/consumer/$tfm"
    mkdir -p "$out"
    cp "$testroot/app/bin/Release/$tfm/"{UsbSharp.dll,UsbSharp.Portable.Contract.{dll,runtimeconfig.json,deps.json}} "$out"
    sha256sum "$out"/UsbSharp*.dll
done
sha256sum artifacts/packages/UsbSharp.0.2.0-preview.1.nupkg
