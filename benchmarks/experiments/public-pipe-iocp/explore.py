"""Matched zero-spin CPU measurements through public ReadAsync/WriteAsync and Task.WhenAny."""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(HERE.parent / 'caller-wait-loop'))
from measure import hash_file, validate as validate_frames

ORDERS = ('PIL', 'ILP', 'LPI', 'LIP', 'IPL', 'PLI')
SPIN = 'System.Threading.ThreadPool.UnfairSemaphoreSpinLimit'
APP = ROOT / 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
BACKENDS = {
    'public': ('pool', 'windows-pool', 'libusbdotnet'),
    'initial': ('pool', 'iocp', 'libusbdotnet'),
    'fast': ('pool', 'iocp-length', 'libusbdotnet'),
    'storage': ('iocp-length', 'iocp-storage', 'libusbdotnet'),
    'workers': ('iocp-length', 'iocp-workers', 'libusbdotnet'),
}


def backend(phase, arm):
    return BACKENDS[phase]['PIL'.index(arm)]


def validate(row, header, phase):
    mode = backend(phase, row['arm'])
    if (row['spin'] != 0 or row['dll'] != header['sha256']['UsbSharp.dll'] or
            row['iocp'] != (mode.startswith('iocp') or mode == 'windows-pool') or row.get('backend', mode) != mode):
        raise ValueError('Backend, spin limit or assembly mismatch')
    if '原位定时及模式已读回' not in row['restored']:
        raise ValueError('Missing configuration readback')
    alt = row.get('alternate')
    if mode in ('iocp-length', 'iocp-storage', 'iocp-workers'):
        if not alt or alt['Mode'] != 'reuse' or alt['Counted']:
            raise ValueError('Single-alternate optimization not verified')
    elif alt is not None:
        raise ValueError('Unexpected alternate-setting experiment')
    validate_frames(dict(arm='C' if row['arm'] == 'L' else 'A', loop='when-any',
                         hot=row['hot'], result=row['result']))


def measure_process(dotnet, native, cfg, phase, block, arm):
    mode = backend(phase, arm)
    env = {k: v for k, v in os.environ.items()
           if not k.upper().startswith(('USBSHARP_', 'COMPLUS_THREADPOOL', 'DOTNET_THREADPOOL'))}
    uses_port = mode.startswith('iocp') or mode == 'windows-pool'
    reuse_alternate = mode in ('iocp-length', 'iocp-storage', 'iocp-workers')
    if mode.startswith('iocp'):
        env['USBSHARP_NATIVE_COMPLETION'] = mode
    if reuse_alternate:
        env['USBSHARP_ALT_QUERY'] = 'reuse'
    cmd = [dotnet, 'exec', '--runtimeconfig', cfg, APP, '--spin-identity']
    cmd += ['libusbdotnet', '8', native] if arm == 'L' else ['usbsharp', '8']
    cmd += ['--read-depth', '4', '--caller-wait', 'when-any']
    with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
        output = proc.communicate()[0].decode('utf8')
        pid = proc.pid
        if proc.returncode:
            raise RuntimeError(output)
    lines = output.splitlines()
    identity = re.fullmatch(r'SpinIdentity=(\d+) Pid=(\d+) UsbSharp=([0-9A-F]+) Runtime=(\S+)', lines[0])
    markers = [s for s in lines if s.startswith('NativeCompletion=')]
    alts = [json.loads(s.split('=', 1)[1]) for s in lines if s.startswith('AlternateStudy=')]
    responses = [json.loads(s) for s in lines if s.startswith('{')]
    readbacks = [s for s in lines if '原位定时及模式已读回' in s]
    if (not identity or int(identity[2]) != pid or len(responses) != 2 or len(readbacks) != 2 or
            markers != (['NativeCompletion=' + mode] * 2 if uses_port else []) or
            len(alts) != (2 if reuse_alternate else 0) or lines.count('CallerWait=when-any') != 1):
        raise ValueError(output)
    for j, (result, msg) in enumerate(zip(responses, readbacks, strict=True)):
        yield dict(block=block, arm=arm, backend=mode, hot=bool(j), spin=int(identity[1]), pid=pid,
                   runtime=identity[4], dll=identity[3].lower(), iocp=uses_port,
                   alternate=alts[j] if alts else None, result=result, restored=msg)


def collect(dest, dotnet, native, phase):
    files = [APP, native, APP.with_suffix('.deps.json'),
             *(APP.with_name(n) for n in ('UsbSharp.dll', 'LibUsbDotNet.dll', 'UsbSharp.Benchmarks.dll'))]
    config = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    config['runtimeOptions']['configProperties'][SPIN] = 0
    header = dict(utc=datetime.now(timezone.utc).isoformat(), sha256={p.name: hash_file(p) for p in files},
                  orders=ORDERS, config=config, phase=phase)
    with TemporaryDirectory() as directory, dest.open('x', encoding='utf8') as log:
        cfg = Path(directory) / 'zero.runtimeconfig.json'
        cfg.write_text(json.dumps(config), 'utf8')
        print(json.dumps(header), file=log, flush=True)
        for block, order in enumerate(ORDERS, 1):
            for arm in order:
                for row in measure_process(dotnet, native, cfg, phase, block, arm):
                    validate(row, header, phase)
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                    if row['hot']:
                        print(block, arm, backend(phase, arm), round(cpu(row['result']), 2), flush=True)
        if {p.name: hash_file(p) for p in files} != header['sha256']:
            raise ValueError('Binary changed during capture')


def cpu(r):
    return r['ProcessCpuMilliseconds'] * 1000 / r['WindowTransfers']


def report(dest):
    header, *rows = map(json.loads, dest.read_bytes().splitlines())
    phase = header.get('phase', 'fast' if header.get('fast', False) else 'initial')
    expected = [(i, arm, hot) for i, order in enumerate(ORDERS, 1) for arm in order for hot in (False, True)]
    if (tuple(header['orders']) != ORDERS or header['config']['runtimeOptions']['configProperties'][SPIN] != 0 or
            [(r['block'], r['arm'], r['hot']) for r in rows] != expected):
        raise ValueError('Incomplete, misconfigured or reordered capture')
    for r in rows:
        validate(r, header, phase)
        if r['runtime'] != rows[0]['runtime'] or r['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Workload or runtime changed')
    hot = {(r['block'], r['arm']): r['result'] for r in rows if r['hot']}
    blocks = range(1, len(ORDERS) + 1)
    for arm in 'PIL':
        sample = [hot[i, arm] for i in blocks]
        metrics = (cpu, lambda r: r['ProcessAllocatedBytes']/r['WindowTransfers'], lambda r: r['FramesPerSecond'],
                   lambda r: r['RxP99Milliseconds'], lambda r: r['DrainMilliseconds'])
        print(arm, backend(phase, arm), 'CPU us, allocated B, frames/s, read P99 ms, drain ms',
              *(round(median(f(r) for r in sample), 4) for f in metrics))
    for label, fn in [('P-I', lambda p,i,l: p-i), ('L/I', lambda p,i,l: l/i), ('I-L/1.5', lambda p,i,l: i-l/1.5)]:
        values = [fn(*(cpu(hot[k, arm]) for arm in 'PIL')) for k in blocks]
        print(label, [round(v, 3) for v in values], 'median', round(median(values), 3))
    print('Hot transfers', sum(r['WindowTransfers'] for r in hot.values()),
          'total verified frames', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    parser.add_argument('--phase', choices=('initial', 'fast', 'storage', 'workers'), default='initial')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--native', type=Path, default=ROOT/'artifacts/libusb-c/libusb-1.0.dll')
    args = parser.parse_args()
    if args.collect:
        collect(args.file, args.dotnet, args.native, args.phase)
    report(args.file)
