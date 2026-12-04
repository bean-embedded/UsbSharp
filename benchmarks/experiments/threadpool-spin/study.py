"""Matched process CPU under default / zero .NET worker semaphore spin."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
from tempfile import TemporaryDirectory
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(HERE.parent / 'caller-wait-loop'))
from measure import validate as validate_workload

ARMS = {'A': ('usbsharp', 'default'), 'B': ('usbsharp', 'zero'),
        'C': ('libusbdotnet', 'default'), 'D': ('libusbdotnet', 'zero')}
ORDERS = ('ABDC', 'BCAD', 'CDBA', 'DACB')  # each arm once at each startup position
WPR_ORDERS = ('AB', 'BA')
KEY = 'System.Threading.ThreadPool.UnfairSemaphoreSpinLimit'
PROFILE = HERE / 'scheduler.wprp'
APP = ROOT / 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
CLI = ROOT / '.dotnet/dotnet.exe'
NATIVE = ROOT / 'artifacts/libusb-c/libusb-1.0.dll'


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check(row, header):
    backend, policy = ARMS[row['arm']]
    if (row['mode'], row['loop'], row['dll']) != (policy, 'when-any', header['sha256']['UsbSharp.dll']):
        raise ValueError('Wrong policy, caller or DLL')
    if not row['runtime'].startswith('11.') or (row['spin'] <= 0 if policy == 'default' else row['spin'] != 0):
        raise ValueError('Unexpected .NET runtime or effective semaphore spin')
    if '原位定时及模式已读回' not in row['restored']:
        raise ValueError('No configuration readback')
    validate_workload(dict(row, arm='A' if backend == 'usbsharp' else 'C'))


def snapshot():
    return {p.name: digest(p) for p in (APP, APP.with_name('UsbSharp.dll'), APP.with_name('UsbSharp.Benchmarks.dll'),
            APP.with_name('LibUsbDotNet.dll'), APP.with_suffix('.deps.json'), NATIVE)}


def collect(path, traces):
    env = {k: v for k,v in os.environ.items() if not k.upper().startswith(('USBSHARP_', 'DOTNET_THREADPOOL', 'COMPLUS_THREADPOOL'))}
    if traces: traces.mkdir(parents=True, exist_ok=False)
    orders = WPR_ORDERS if traces else ORDERS
    with TemporaryDirectory() as tmp, path.open('x', encoding='utf8') as log:
        original_config = APP.with_suffix('.runtimeconfig.json').read_bytes()
        configs = {}
        for policy in ('default', 'zero'):
            base = json.loads(original_config)
            props = base['runtimeOptions']['configProperties']
            if KEY in props: raise ValueError('Expected an unmodified default runtimeconfig')
            if policy == 'zero': props[KEY] = 0
            config = Path(tmp) / (policy+'.runtimeconfig.json')
            config.write_text(json.dumps(base, indent=2), encoding='utf8')
            configs[policy] = config
        header = dict(utc=datetime.now(timezone.utc).isoformat(), orders=orders, wpr=bool(traces), sha256=snapshot(),
                      configs={k:json.loads(p.read_bytes()) for k,p in configs.items()}, profile=digest(PROFILE) if traces else None)
        print(json.dumps(header), file=log, flush=True)
        for i, order in enumerate(orders, 1):
            for arm in order:
                backend, policy = ARMS[arm]
                cmd = [CLI if CLI.is_file() else 'dotnet', 'exec', '--runtimeconfig', configs[policy], APP, '--spin-identity', backend, '8']
                if backend == 'libusbdotnet': cmd.append(NATIVE)
                cmd.extend(['--read-depth','4','--caller-wait','when-any'])
                instance = 'UsbSpin-'+uuid.uuid4().hex
                etl = f'{i}-{policy}.etl' if traces else None
                if traces: subprocess.run(['wpr','-start',str(PROFILE)+'!UsbWindows','-filemode','-instancename',instance],check=True)
                try:
                    with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
                        raw, _ = proc.communicate()
                        try: text = raw.decode('utf8')
                        except UnicodeDecodeError: text = raw.decode('mbcs')
                        if proc.returncode: raise RuntimeError(text)
                finally:
                    if traces:
                        try: subprocess.run(['wpr','-stop',traces/etl,'-skipPdbGen','-instancename',instance],check=True)
                        except BaseException:
                            subprocess.run(['wpr','-cancel','-instancename',instance]); raise
                lines = text.splitlines()
                ident = re.fullmatch(r'SpinIdentity=(\d+) Pid=(\d+) UsbSharp=([0-9A-F]+) Runtime=(\S+)', lines[0])
                results = [json.loads(s) for s in lines if s.startswith('{')]
                restored = [s for s in lines if '原位定时及模式已读回' in s]
                if not ident or int(ident[2]) != proc.pid or (len(results),len(restored),lines.count('CallerWait=when-any')) != (2,2,1):
                    raise ValueError(text)
                for j,r in enumerate(results):
                    row = dict(block=i,arm=arm,mode=policy,loop='when-any',pid=proc.pid,spin=int(ident[1]),dll=ident[3].lower(),
                               runtime=ident[4],etl=etl,hot=bool(j),result=r,restored=restored[j])
                    check(row, header)
                    print(json.dumps(row,ensure_ascii=False), file=log, flush=True)
                print(f'{i}/{len(orders)} {backend} {policy} spin={ident[1]} {results[1]["WindowTransfers"]} transfers',flush=True)
        if snapshot() != header['sha256']: raise ValueError('Binaries changed')


def load(path):
    h,*rows = map(json.loads,path.read_bytes().splitlines())
    validate_capture(h, rows)
    return h, rows


def validate_capture(h, rows):
    orders = WPR_ORDERS if h['wpr'] else ORDERS
    if tuple(h['orders']) != orders or [(r['block'],r['arm'],r['hot']) for r in rows] != [
        (i,a,hot) for i,o in enumerate(orders,1) for a in o for hot in (False,True)]: raise ValueError('Incomplete schedule')
    default, zero = (json.loads(json.dumps(h['configs'][p])) for p in ('default','zero'))
    value = zero['runtimeOptions']['configProperties'].pop(KEY)
    if type(value) != int or value != 0 or KEY in default['runtimeOptions']['configProperties'] or default != zero:
        raise ValueError('Runtime configs must differ only by a numeric zero')
    if len({r['runtime'] for r in rows}) != 1: raise ValueError('Runtime version changed during capture')
    expected_spin = {r['spin'] for r in rows if r['mode'] == 'default'}
    if len(expected_spin) != 1: raise ValueError('Default spin changed between processes')
    for cold, hot in zip(rows[::2], rows[1::2]):
        if cold['pid'] != hot['pid'] or cold['spin'] != hot['spin']:
            raise ValueError('Hot window belongs to a different process or policy')
    for r in rows:
        check(r,h)
        if r['result']['Workload'] != rows[0]['result']['Workload']: raise ValueError('Changed firmware or board timing')


def cpu(r): return 1000*r['ProcessCpuMilliseconds']/r['WindowTransfers']


def summarize(path):
    h, rows = load(path)
    runs = {(r['block'],r['arm']):r['result'] for r in rows if r['hot']}
    groups = range(1,len(h['orders'])+1)
    print('Default minus zero CPU us/transfer')
    for a,b in ([('A','B')] if h['wpr'] else [('A','B'),('C','D')]):
        d = [cpu(runs[i,a])-cpu(runs[i,b]) for i in groups]; print(a,b, [round(v,3) for v in d], 'median',round(median(d),3))
    if not h['wpr']:
        for a,c in [('A','C'),('B','D')]:
            r = [cpu(runs[i,c])/cpu(runs[i,a]) for i in groups]; print('efficiency',a,c,[round(v,4) for v in r], 'median',round(median(r),4))
    for arm in sorted({a for _, a in runs}):
        data = [runs[i,arm] for i in groups]
        print(arm,'CPU, frames/s, P99 ms, drain ms',*(round(median(fn(r) for r in data),4) for fn in
              (cpu,lambda r:r['FramesPerSecond'],lambda r:r['RxP99Milliseconds'],lambda r:r['DrainMilliseconds'])))
    print('verified frames including warmup:',sum(r['result']['RxVerified'] for r in rows))


if __name__=='__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('file', type=Path)
    p.add_argument('--collect', action='store_true')
    p.add_argument('--traces', type=Path)
    args = p.parse_args()
    if args.traces and not args.collect: p.error('--traces requires --collect')
    if args.collect: collect(args.file,args.traces)
    summarize(args.file)
