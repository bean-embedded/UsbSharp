"""Build the archived event loop and the general session against the same library source."""
import io
import os
from pathlib import Path
import shutil
import subprocess as sp
import sys
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
OUT = Path(sys.argv[1]).resolve()
OUT.mkdir(parents=True, exist_ok=False)
cli = ROOT / '.dotnet/dotnet.exe'
if not cli.exists(): cli = 'dotnet'

def archive(rev, dest, *paths):
    with ZipFile(io.BytesIO(sp.check_output(['git','-C',ROOT,'archive','--format=zip',rev,*paths]))) as z:
        z.extractall(dest)

def edit(path, old, new):
    s = path.read_text(encoding='utf-8-sig')
    if s.count(old) != 1: raise ValueError(f'{path}: missing unique anchor {old}')
    path.write_text(s.replace(old,new), encoding='utf-8')

archive('9fb37c1', OUT)
for patch in ('winusb-wait-set/prototype.patch','bulk-in-depth/depth.patch'):
    sp.run(['git','apply','--ignore-space-change',HERE.parent/patch],cwd=OUT,check=True,
           env={**os.environ,'GIT_CEILING_DIRECTORIES':str(OUT.parent)})
lib = OUT/'src/UsbSharp/UsbSharp'
# The legacy binder is isolated here and used solely by the archived prototype.
old = (lib/'UsbDevice.cs').read_text(encoding='utf-8-sig')
a = old.rindex('        internal unsafe',0,old.index('BindExperimentEndpoint(')); b = old.index('        private unsafe bool CancelRequest',a)
legacy = old[a:b]
shutil.copytree(ROOT/'src/UsbSharp/UsbSharp',lib,dirs_exist_ok=True,ignore=shutil.ignore_patterns('bin','obj'))
(lib/'PrototypeBinding.cs').write_text('using System.Runtime.InteropServices;\nusing Microsoft.Win32.SafeHandles;\nusing UsbSharp.Interop;\nusing UsbSharp.Transfers;\nnamespace UsbSharp;\npublic sealed partial class UsbDevice {\n'+legacy+'}\n',encoding='utf-8')
bench = OUT/'benchmarks/UsbSharp.Benchmarks'
shutil.copyfile(HERE/'SessionAdapter.cs',bench/'SessionAdapter.cs')
edit(bench/'CanLoopback.cs', 'useEvents ? "WinUSB wait set (experiment)"',
     'useEvents ? (Environment.GetEnvironmentVariable("USBSHARP_SESSION") == "1" ? "UsbSharp multi-endpoint session" : "WinUSB wait set (experiment)")')
w = bench/'CanPipeWorkers.cs'
edit(w,'    private WinUsbWaitSet?', '    internal SessionAdapter? Session;\n    private WinUsbWaitSet?')
edit(w,'                UsbEndpoint[] slots', '''                if (Environment.GetEnvironmentVariable("USBSHARP_SESSION") == "1")
                {
                    workers.Session = new SessionAdapter(device, endpoints, workers._completion, CanLoopbackStream.ReadDepth);
                    return workers;
                }
                UsbEndpoint[] slots''')
edit(w,'    internal long WaitCalls', '    internal bool LastSignaled;\n    internal long WaitCalls')
edit(w,'        if (remaining <= 0) return;', '        LastSignaled = false;\n        if (remaining <= 0) return;')
edit(w,' SignaledWaits++;', ' { SignaledWaits++; LastSignaled = true; }')
edit(w,'        Submissions++;','        Submissions++;\n        if (Session is not null) return Session.Submit(address, readSlot, buffer, stop);')
edit(w,'if (_events is null ? _completion.WaitOne(timeout) : _events.Wait(timeout, head))','if (Session?.Wait(timeout) ?? (_events is null ? _completion.WaitOne(timeout) : _events.Wait(timeout, head)))')
edit(w,'=> _events?.CancelPending()','=> Session?.Cancel() ?? _events?.CancelPending()')
edit(w,'            _events?.Dispose();','            Session?.Dispose();\n            _events?.Dispose();')
f=bench/'CanLoopbackStream.cs'
edit(f,'new byte[7 * TxSize], statusBuffer = new byte[512]','workers?.Session?.Buffer(1, 0) ?? new byte[7 * TxSize], statusBuffer = workers?.Session?.Buffer(0, 0) ?? new byte[512]')
edit(f,'Select(_ => new byte[4096])','Select(i => workers?.Session?.Buffer(2, i) ?? new byte[4096])')
edit(f,'            long allocationBaseline', '''            bool probe = Environment.GetEnvironmentVariable("USBSHARP_SWITCH_PROBE") == "1";
            long harvested = 0;
            long csStart = probe ? SwitchProbe.Snapshot() : -1;
            long allocationBaseline''')
edit(f,'                if (reads[head].IsCompleted)', '                int beforeHarvest = windowTransfers;\n                if (reads[head].IsCompleted)')
edit(f,'                if (stopping && !write.Active && receiver.Frames == issued) break;', '                if (workers?.LastSignaled == true) harvested += windowTransfers - beforeHarvest;\n                if (stopping && !write.Active && receiver.Frames == issued) break;')
edit(f,'SignaledWaits={workers.SignaledWaits-wakes}', 'SignaledWaits={workers.SignaledWaits-wakes} Harvested={harvested}')
edit(f,'                    if (workers is not null) Console.WriteLine', '''                    if (probe) {
                        long csEnd = SwitchProbe.Snapshot();
                        Console.WriteLine($"ContextSwitches={(csStart >= 0 && csEnd >= csStart ? csEnd-csStart : -1)}");
                    }
                    if (workers is not null) Console.WriteLine''')
comp='benchmarks/UsbSharp.LibUsbDotNetComparison'
sp.run([cli,'build',OUT/comp,'-c','Release','-warnaserror','--nologo','-v:q'],check=True)
# Ordinary ReadAsync/WriteAsync use the benchmark and library from the merged master revision.
archive('3cdcba1', OUT/'master')
edit(OUT/'master'/comp/'Program.cs','await CanLoopback.RunAsync(seconds, 14','await CanLoopback.RunAsync(round == 1 && rounds == 2 ? 2 : seconds, 14')
sp.run([cli,'build',OUT/'master'/comp,'-c','Release','-warnaserror','--nologo','-v:q'],check=True)
helper = OUT/comp/'bin/Release/net11.0-windows/switches.dll'
sp.run(['gcc','-O2','-Wall','-Wextra','-Werror','-shared',HERE/'switches.c','-lpdh','-o',helper],check=True)
sp.run(['pwsh','-NoProfile','-File',ROOT/'benchmarks/libusb-c/build.ps1','-LibUsbRoot',ROOT/'artifacts/libusb-1.0.30'],check=True)
shutil.copyfile(helper,ROOT/'artifacts/libusb-c/switches.dll')
