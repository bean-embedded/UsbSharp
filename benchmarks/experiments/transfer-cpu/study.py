"""Collect matched hot windows using the same Release executable and USB library."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
APP = ROOT / 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
CLI = ROOT / '.dotnet/dotnet.exe'
ORDERS = ('PS', 'SP', 'SP', 'PS', 'PS', 'SP')
MODES = {'P': 'pool', 'S': 'session'}
PROVIDER = 'dd2d0049-3f28-52d4-e8fe-a34af1177d99'


def check(row):
    r = row['result']
    ordinary = row['mode'] == 'pool'
    layout = (r['Backend'], r['Seconds'], r['Window'], r['RxDepth'], r['RxBlockBytes'], r['MaxTxBatchFrames'], r['RawIo'])
    if layout != ('UsbSharp' if ordinary else 'UsbSharp multi-endpoint session', 8 if row['hot'] else 2, 14, 4, 4096, 7, False):
        raise ValueError(f'Unexpected workload: {layout}')
    n, board = r['RxVerified'], r['Board']
    if n <= 0 or any(v != n for v in [r['TxConfirmed'], board['Admitted'], board['Completed'], board['Received']]):
        raise ValueError('Frame counts differ')
    if any([r['Missing'], r['Duplicates'], r['TailBytes'], board['Failed'], board['TxDropped'], board['RxDropped']]):
        raise ValueError('Payload, board counters or incomplete frame')
    if min(r['WindowTransfers'], r['ProcessCpuMilliseconds'], r['RxLatencySamples']) <= 0 or not row['restored']:
        raise ValueError('Missing measurement or configuration readback')


def binaries():
    return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in
            [APP, APP.with_name('UsbSharp.dll'), APP.with_name('UsbSharp.Benchmarks.dll')]}


def collect(dest, trace_dir, blocks):
    files = binaries()
    orders = ORDERS[:4] if trace_dir else ORDERS
    if trace_dir:
        trace_dir.mkdir(parents=True, exist_ok=False)
    env = {k: v for k, v in os.environ.items() if not k.startswith('USBSHARP_')}
    workload = None
    with dest.open('x', encoding='utf-8') as log:
        print(json.dumps(dict(utc=datetime.now(timezone.utc).isoformat(), sha256=files, wpr=bool(trace_dir), orders=orders, blocks=blocks, profileSha256=hashlib.sha256((HERE/'windows.wprp').read_bytes()).hexdigest() if trace_dir else None)), file=log, flush=True)
        for i, order in enumerate(orders, 1):
            if i not in blocks: continue
            for c in order:
                mode = MODES[c]
                trace = f'{i}-{mode}.etl' if trace_dir else None
                instance = 'UsbSharp-' + uuid.uuid4().hex
                if trace:
                    subprocess.run(['wpr', '-start', str(HERE/'windows.wprp')+'!UsbWindows', '-filemode', '-instancename', instance], check=True)
                try:
                    with subprocess.Popen([CLI if CLI.exists() else 'dotnet', APP, '--cpu-diff', mode], stdout=subprocess.PIPE,
                                          stderr=subprocess.STDOUT, env=env) as process:
                        raw, _ = process.communicate()
                        try: text = raw.decode('utf-8')
                        except UnicodeDecodeError: text = raw.decode('mbcs')
                        if process.returncode:
                            raise RuntimeError(text)
                finally:
                    if trace:
                        try:
                            subprocess.run(['wpr', '-stop', trace_dir/trace, '-skipPdbGen', '-instancename', instance], check=True)
                        except BaseException:
                            subprocess.run(['wpr', '-cancel', '-instancename', instance]); raise
                lines = text.splitlines()
                ident = re.fullmatch(r'CpuDiff=(\w+) Pid=(\d+) UsbSharp=([0-9A-F]+) Provider=([0-9a-f-]+)', lines[0])
                if not ident or ident.groups() != (mode, str(process.pid), files['UsbSharp.dll'].upper(), PROVIDER):
                    raise ValueError(f'Unexpected process or DLL: {lines[0]}')
                results = [json.loads(s) for s in lines if s.startswith('{')]
                restored = [s for s in lines if '原位定时及模式已读回' in s]
                if len(restored) != 2 or len(results) != 2:
                    raise ValueError(text)
                for j, result in enumerate(results):
                    row = dict(block=i, mode=mode, pid=process.pid, dll=ident[3].lower(), etl=trace, hot=bool(j), result=result, restored=restored[j])
                    check(row)
                    workload = workload or result['Workload']
                    if workload != result['Workload']:
                        raise ValueError('Board or bus configuration changed')
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                print(f'{i}/{len(orders)} {mode} {results[1]["WindowTransfers"]} transfers', flush=True)
        if binaries() != files:
            raise ValueError('Measured binaries changed')


def load(path):
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    expected = ORDERS[:4] if header['wpr'] else ORDERS
    if tuple(header['orders']) != expected or [(r['block'], r['mode'], r['hot']) for r in rows] != [
        (i, MODES[c], hot) for i, order in enumerate(expected, 1) if i in header.get('blocks', range(1, len(expected)+1)) for c in order for hot in (False, True)]:
        raise ValueError('Incomplete or misordered capture')
    for r in rows:
        check(r)
        if r['dll'] != header['sha256']['UsbSharp.dll'] or r['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Different DLL or workload')
    return header, rows


def cpu(r):
    return 1000 * r['ProcessCpuMilliseconds'] / r['WindowTransfers']


def summarize(path):
    _, rows = load(path)
    runs = {(r['block'], r['mode']): r['result'] for r in rows if r['hot']}
    delta = []
    for i in sorted({i for i, mode in runs}):
        p, s = (cpu(runs[i, mode]) for mode in MODES.values())
        delta.append(p-s)
        print(f'{i}: {p:.2f} {s:.2f} {p-s:+.2f}')
    print(f'Paired median {median(delta):+.2f} us/transfer; {sum(r["result"]["RxVerified"] for r in rows)} verified frames incl. warmup')
    for mode in MODES.values():
        results = [r for (i, m), r in runs.items() if m == mode]
        print(mode, 'CPU / frames/s / P99 ms / drain ms', *(round(median(f(r) for r in results), 3) for f in
              [cpu, lambda r: r['FramesPerSecond'], lambda r: r['RxP99Milliseconds'], lambda r: r['DrainMilliseconds']]))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    parser.add_argument('--wpr-dir', type=Path, help='Fresh, local ETL directory for the separate diagnostic pairs')
    parser.add_argument('--wpr-blocks', type=int, nargs='+', choices=range(1,5), help='Repeat complete diagnostic pairs after trace loss')
    args = parser.parse_args()
    if args.wpr_blocks and not args.wpr_dir: parser.error('--wpr-blocks requires --wpr-dir')
    if args.wpr_dir and not args.collect: parser.error('--wpr-dir requires --collect')
    if args.collect: collect(args.file, args.wpr_dir, args.wpr_blocks or list(range(1, 5 if args.wpr_dir else 7)))
    summarize(args.file)
