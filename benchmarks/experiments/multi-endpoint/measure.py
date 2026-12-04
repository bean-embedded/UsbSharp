"""Interleave four transports; diagnose the three event loops in separate windows."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from datetime import datetime, timezone
from statistics import median

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DLL = Path('benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll')
MODES = ('ordinary','prototype','session','native')
SCHEDULE = [('compare', order) for order in ('ABDC','BCAD','CDBA','DACB')]
SCHEDULE += [('switches', order) for order in ('BCD','CDB','DBC')]


def validate(row):
    r = row['result']
    if (r['Seconds'], r['Window'], r['RxDepth'], r['RawIo']) != (5 if row['hot'] else 2, 14, 4, False):
        raise ValueError('Wrong measurement window or pipe settings')
    board = r['Board']
    if not (r['RxVerified'] == r['TxConfirmed'] == board['Admitted'] == board['Received'] == board['Completed'] > 0):
        raise ValueError('Host and board frame counts differ')
    if any((r['Duplicates'], r['Missing'], board['Failed'], board['TxDropped'], board['RxDropped'], r.get('TailBytes', 0))):
        raise ValueError('Invalid loopback frame accounting')
    if r['WindowTransfers'] <= 0 or r['ProcessCpuMilliseconds'] <= 0:
        raise ValueError('Invalid CPU or transfer count')
    load = r['Workload']
    if not (load['Firmware'].startswith('AUS 2.0.3') and load['CanClockHz'] == 80000000 and
            load['ChannelTiming'].upper() == '2902001D000A00020001000C00030003000000000000'):
        raise ValueError('Changed board configuration')
    backends = {'session':'UsbSharp multi-endpoint session','prototype':'WinUSB wait set (experiment)',
                'ordinary':'UsbSharp','native':'C + libusb 1.0.30'}
    if r['Backend'] != backends[row['mode']]:
        raise ValueError(f"Unexpected backend for {row['mode']}: {r['Backend']}")
    if row['phase'] == 'switches' and not (r['ContextSwitches'] > 0 and 0 < r['Wakes'] <= r['Waits'] and r['Harvested'] > 0):
        raise ValueError('Missing scheduling counters')


def measure(build, dest):
    native = ROOT/'artifacts/libusb-c/usb2canfd-libusb-c.exe'
    cli = ROOT/'.dotnet/dotnet.exe'
    if not cli.exists(): cli = 'dotnet'
    files = [build/DLL, build/DLL.with_name('UsbSharp.dll'), build/DLL.with_name('UsbSharp.Benchmarks.dll'),
             build/'master'/DLL, build/'master'/DLL.with_name('UsbSharp.dll'), build/'master'/DLL.with_name('UsbSharp.Benchmarks.dll'),
             native,native.with_name('libusb-1.0.dll'),native.with_name('switches.dll')]
    with dest.open('x', encoding='utf-8') as f:
        f.write(json.dumps({'utc':datetime.now(timezone.utc).isoformat(), 'files': {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest() for p in files}})+'\n')
        for block, (phase, order) in enumerate(SCHEDULE, 1):
            for char in order:
                mode = MODES[ord(char)-ord('A')]
                env = {k:v for k,v in os.environ.items() if not k.startswith('USBSHARP_')}
                env['USBSHARP_READ_DEPTH'] = '4'
                if phase == 'switches': env['USBSHARP_SWITCH_PROBE'] = '1'
                if mode == 'session': env['USBSHARP_SESSION'] = '1'
                if mode == 'native': cmd = [native, '5', '14', 'raw-off']
                elif mode == 'ordinary': cmd = [cli,build/'master'/DLL,'usbsharp','5','2','--read-depth','4']
                else: cmd = [cli,build/DLL,'usbsharp-events','5']
                run = subprocess.run(cmd, env=env, capture_output=True, encoding='utf-8', errors='replace')
                if run.returncode: raise RuntimeError(f'{mode}: {run.stdout}\n{run.stderr}')
                lines = run.stdout.splitlines()
                data = [json.loads(s) for s in lines if s.startswith('{')]
                restored = [s for s in lines if '原位定时及模式已读回' in s or 'restored and read back' in s]
                if len(data)!=2 or len(restored)!=2: raise ValueError(run.stdout)
                counters = [dict((k,int(v)) for k,v in re.findall(r'(\w+)=(-?\d+)',s)) for s in lines if s.startswith(('WindowWaits=','WindowTransfers='))]
                switches = [int(s.split('=')[1]) for s in lines if s.startswith('ContextSwitches=')]
                for i, r in enumerate(data):
                    if mode == 'native':
                        setup = [s for s in lines if s.startswith('CAN0 original=')][i]
                        version = [s for s in lines if s.startswith('AUS')][i]
                        timing,clock = re.search(r'workload=(\w+) clock=(\d+)',setup).groups()
                        r['Workload']={'Firmware':version.split(',')[0], 'CanClockHz':int(clock),'ChannelTiming':timing}
                    elif mode != 'ordinary':
                        c = counters[i]; r.update(Waits=c['WindowWaits'], Wakes=c['SignaledWaits'], Harvested=c['Harvested'])
                        if switches: r['ContextSwitches']=switches[i]
                    row = dict(block=block, phase=phase, mode=mode, hot=bool(i), result=r, restored=restored[i])
                    validate(row)
                    f.write(json.dumps(row, ensure_ascii=False) + '\n')
                f.flush(); print(block,phase,mode,data[-1]['RxVerified'],flush=True)


def summarize(path):
    rows=[json.loads(s) for s in path.read_text(encoding='utf-8').splitlines()[1:]]
    expected = [(i, phase, MODES[ord(c)-65], hot)
                for i, (phase, order) in enumerate(SCHEDULE, 1) for c in order for hot in (False, True)]
    if [(r['block'],r['phase'],r['mode'],r['hot']) for r in rows] != expected:
        raise ValueError('Incomplete or misordered comparison')
    for row in rows:
        validate(row)
    print('verified frames incl warmup:',sum(x['result']['RxVerified'] for x in rows))
    for phase in ('compare','switches'):
        for mode in MODES:
            runs=[x['result'] for x in rows if x['mode']==mode and x['phase']==phase and x['hot']]
            if not runs: continue
            if len(runs)!=(4 if phase=='compare' else 3): raise ValueError('incomplete capture')
            def stat(f): return round(median(f(r) for r in runs),4)
            if phase=='compare':
                print(mode,'CPU us/transfer, B/transfer, frames/s, RX P99 ms, drain ms',stat(lambda r:1000*r['ProcessCpuMilliseconds']/r['WindowTransfers']),
                      None if mode=='native' else stat(lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers']),stat(lambda r:r['FramesPerSecond']),stat(lambda r:r['RxP99Milliseconds']),stat(lambda r:r['DrainMilliseconds']))
            else:
                print(mode,'waits,wakes,thread switches per 10k transfers; completions/wake',
                      *(stat(lambda r:10000*r[k]/r['WindowTransfers']) for k in ['Waits','Wakes','ContextSwitches']),stat(lambda r:r['Harvested']/r['Wakes']))

if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('file',type=Path);parser.add_argument('--build',type=Path);args=parser.parse_args()
    if args.build: measure(args.build.resolve(),args.file)
    summarize(args.file)
