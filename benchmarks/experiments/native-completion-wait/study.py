"""Reproduce the three-arm depth-four native completion comparison."""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
from statistics import median
import subprocess
import sys

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(HERE.parent / 'caller-wait-loop'))
from measure import hash_file, validate as validate_frame_counts

# Each mode occupies each startup position twice; every ordered triple occurs once.
ORDERS = ('PTL', 'TLP', 'LPT', 'LTP', 'TPL', 'PLT')
MODES = {'P': 'pool', 'T': 'device-thread', 'L': 'libusbdotnet'}


def validate(row):
    mode = row['mode']
    if row['caller'] != 'when-any' or row['deviceThread'] != (mode == 'device-thread'):
        raise ValueError('Unexpected caller loop or native completion mechanism')
    validate_frame_counts(dict(arm='C' if mode == 'libusbdotnet' else 'A', loop='when-any',
                               hot=row['hot'], result=row['result']))
    if '原位定时及模式已读回' not in row['restored']:
        raise ValueError('Missing configuration readback')


def collect(path, app, native):
    cli = ROOT / '.dotnet/dotnet.exe'
    if not cli.is_file(): cli = 'dotnet'
    files = [app, native, *(app.with_name(n) for n in ('UsbSharp.Benchmarks.dll','UsbSharp.dll','LibUsbDotNet.dll'))]
    identity = {p.name:hash_file(p) for p in files}
    workload = None
    with path.open('x', encoding='utf-8') as f:
        f.write(json.dumps(dict(utc=datetime.now(timezone.utc).isoformat(), sha256=identity, orders=ORDERS))+'\n')
        for block, order in enumerate(ORDERS, 1):
            for label in order:
                mode = MODES[label]
                env = {k:v for k,v in os.environ.items() if not k.startswith('USBSHARP_')}
                if mode == 'device-thread': env['USBSHARP_NATIVE_COMPLETION'] = mode
                cmd = ([cli,app,'libusbdotnet','8',native] if mode == 'libusbdotnet' else [cli,app,'usbsharp','8'])
                cmd.extend(['--read-depth','4','--caller-wait','when-any'])
                output = subprocess.run(cmd, env=env, capture_output=True, encoding='utf-8')
                if output.returncode: raise RuntimeError(output.stdout+'\n'+output.stderr)
                lines = output.stdout.splitlines()
                observed = lines.count('NativeCompletion=device-thread')
                replies = [json.loads(s) for s in lines if s.startswith('{')]
                restored = [s for s in lines if '原位定时及模式已读回' in s]
                if (len(replies), len(restored), lines.count('CallerWait=when-any'), observed) != (2,2,1,2 if mode=='device-thread' else 0):
                    raise ValueError(output.stdout)
                for i,r in enumerate(replies):
                    row = dict(block=block,mode=mode,caller='when-any',deviceThread=bool(observed),hot=bool(i),result=r,restored=restored[i])
                    validate(row)
                    if workload is None: workload = r['Workload']
                    if workload != r['Workload']: raise ValueError('Device workload changed')
                    f.write(json.dumps(row,ensure_ascii=False)+'\n')
                f.flush()
                print(f'{block}/6 {mode} {replies[1]["RxVerified"]} frames',flush=True)
        if any(hash_file(p)!=identity[p.name] for p in files): raise ValueError('Binary changed during capture')


def analyze(path):
    header,*rows = map(json.loads,path.read_bytes().splitlines())
    expected = [(i, MODES[c], hot) for i,order in enumerate(ORDERS,1) for c in order for hot in (False,True)]
    if tuple(header['orders']) != ORDERS or [(r['block'],r['mode'],r['hot']) for r in rows] != expected:
        raise ValueError('Incomplete or misordered capture')
    for r in rows:
        validate(r)
        if r['result']['Workload'] != rows[0]['result']['Workload']: raise ValueError('Mismatched board or timing')
    hot = {(r['block'],r['mode']):r['result'] for r in rows if r['hot']}
    def cpu(r): return 1000 * r['ProcessCpuMilliseconds'] / r['WindowTransfers']
    savings, ratios, targets = [], [], []
    for i in range(1,len(ORDERS)+1):
        a,b,c = [cpu(hot[i,mode]) for mode in MODES.values()]
        savings.append(a-b); ratios.append(c/b); targets.append(c/1.5)
        print(f'{i} {ORDERS[i-1]} savings {a-b:.3f} us; CPU {a:.3f}/{b:.3f}/{c:.3f}; efficiency {c/b:.4f}x')
    print('median savings',median(savings),'positive',sum(v>0 for v in savings), 'median efficiency',median(ratios),
          'met target',sum(v>=1.5 for v in ratios),'median target',median(targets))
    for mode in MODES.values():
        data = [hot[i,mode] for i in range(1,len(ORDERS)+1)]
        print(mode, 'CPU us', median(map(cpu,data)), *(f'{key} {median(r[key] for r in data):.4f}' for key in
              ('FramesPerSecond','RxP99Milliseconds','DrainMilliseconds')), 'verified frames',sum(r['RxVerified'] for r in data))
    print('verified including warmup',sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file',type=Path); parser.add_argument('--app',type=Path); parser.add_argument('--native',type=Path)
    args=parser.parse_args()
    if bool(args.app)!=bool(args.native): parser.error('Supply both --app and --native')
    if args.app: collect(args.file,args.app.resolve(),args.native.resolve())
    analyze(args.file)
