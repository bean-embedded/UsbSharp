"""Paired four-arm comparison of the completion wait loop at read depth four."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
from datetime import datetime, timezone
from statistics import median

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
ARMS = {'A': ('usbsharp', 'when-any'), 'B': ('usbsharp', 'notify'),
        'C': ('libusbdotnet', 'when-any'), 'D': ('libusbdotnet', 'notify')}
ORDERS = ['ABDC', 'BCAD', 'CDBA', 'DACB', 'DACB', 'CDBA', 'BCAD', 'ABDC']


def hash_file(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def validate(row):
    r = row['result']
    board = r['Board']
    expected = r['RxVerified']
    counts = [r['TxConfirmed'], board['Admitted'], board['Completed'], board['Received']]
    if expected <= 0 or any(n != expected for n in counts):
        raise ValueError('Frame counts differ between host and board')
    if any([r['Missing'], r['Duplicates'], r['TailBytes'], board['Failed'], board['TxDropped'], board['RxDropped']]):
        raise ValueError('Lost, duplicate, incomplete or rejected frames')
    backend, loop = ARMS[row['arm']]
    if r['Backend'] != {'usbsharp': 'UsbSharp', 'libusbdotnet':'LibUsbDotNet 3.0.224 / libusb 1.0.30'}[backend] or loop != row['loop']:
        raise ValueError(f"Unexpected backend or loop: {r['Backend']} / {row['loop']}")
    actual = (r['Seconds'], r['Window'], r['RxDepth'], r['RxBlockBytes'], r['MaxTxBatchFrames'], r['RawIo'])
    if actual != (8 if row['hot'] else 2, 14, 4, 4096, 7, False):
        raise ValueError(f'Unexpected workload: {actual}')
    if r['WindowTransfers'] <= 0 or r['ProcessCpuMilliseconds'] <= 0 or r['RxLatencySamples'] <= 0 or r['DrainMilliseconds'] < 0:
        raise ValueError('Invalid measurement')


def measure(app, native, dest):
    dotnet = ROOT / '.dotnet/dotnet.exe'
    files = [app, *(app.with_name(name) for name in ('UsbSharp.Benchmarks.dll', 'UsbSharp.dll', 'LibUsbDotNet.dll')), native]
    identity = {p.name: hash_file(p) for p in files}
    env = {k: v for k, v in os.environ.items() if not k.startswith('USBSHARP_')}
    workload = None
    with dest.open('x', encoding='utf-8') as log:
        log.write(json.dumps({'utc': datetime.now(timezone.utc).isoformat(), 'sha256': identity, 'orders': ORDERS})+'\n')
        for block, order in enumerate(ORDERS, 1):
            for arm in order:
                backend, loop = ARMS[arm]
                command = [dotnet, app, backend, '8']
                if backend == 'libusbdotnet': command.append(native)
                command.extend(['--read-depth', '4', '--caller-wait', loop])
                output = subprocess.run(command, capture_output=True, encoding='utf-8', env=env)
                if output.returncode: raise RuntimeError(output.stdout+'\n'+output.stderr)
                lines = output.stdout.splitlines()
                results = [json.loads(line) for line in lines if line.startswith('{')]
                restored = [line for line in lines if '原位定时及模式已读回' in line]
                if len(results) != 2 or len(restored) != 2 or f'CallerWait={loop}' not in lines:
                    raise ValueError(output.stdout)
                for i, result in enumerate(results):
                    row = dict(block=block, arm=arm, loop=loop, hot=bool(i), result=result, restored=restored[i])
                    validate(row)
                    if workload is None: workload = result['Workload']
                    if result['Workload'] != workload: raise ValueError('Firmware or CAN timing changed')
                    log.write(json.dumps(row, ensure_ascii=False)+'\n')
                log.flush()
                print(f'{block}/{len(ORDERS)} {backend} {loop}: {results[1]["RxVerified"]} frames', flush=True)
        if any(hash_file(p) != identity[p.name] for p in files): raise ValueError('A measured binary changed')


def analyze(path):
    header, *rows = [json.loads(line) for line in path.read_bytes().splitlines()]
    schedule = [(block, arm, hot) for block, order in enumerate(ORDERS, 1) for arm in order for hot in (False, True)]
    if header['orders'] != ORDERS or [(r['block'], r['arm'], r['hot']) for r in rows] != schedule:
        raise ValueError('Missing or misordered window')
    for r in rows: validate(r)
    if any(r['result']['Workload'] != rows[0]['result']['Workload'] for r in rows): raise ValueError('Changed workload')
    runs = {(r['block'],r['arm']):r['result'] for r in rows if r['hot']}
    def cpu(r):
        return 1000 * r['ProcessCpuMilliseconds'] / r['WindowTransfers']

    for label, a, b in [('UsbSharp', 'A', 'B'), ('LibUsbDotNet', 'C', 'D')]:
        pairs = [(runs[i, a], runs[i, b]) for i in range(1, len(ORDERS) + 1)]
        savings = [cpu(x) - cpu(y) for x, y in pairs]
        print(label, 'paired CPU savings', [round(x, 3) for x in savings], 'median', round(median(savings), 3))
        for key in ['cpu', 'FramesPerSecond', 'RxP99Milliseconds', 'DrainMilliseconds']:
            values = [(cpu(x), cpu(y)) if key == 'cpu' else (x[key], y[key]) for x, y in pairs]
            print(key, 'A/B medians', *(round(median(col), 4) for col in zip(*values)))
        print('verified A/B', *(sum(r['RxVerified'] for r in col) for col in zip(*pairs)))
    for a, b in [('A', 'C'), ('B', 'D')]:
        ratios = [cpu(runs[i, b]) / cpu(runs[i, a]) for i in range(1, len(ORDERS) + 1)]
        print(ARMS[a][1], 'paired UsbSharp / LibUsbDotNet transfers per CPU second', round(median(ratios), 4))
    print('verified frames incl warmup',sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--app', type=Path)
    parser.add_argument('--native', type=Path)
    args=parser.parse_args()
    if bool(args.app) != bool(args.native): parser.error('--app and --native must be supplied together')
    if args.app: measure(args.app.resolve(), args.native.resolve(), args.file)
    analyze(args.file)
