"""Collect or replay the independently fixed public-API acceptance schedule."""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory

from explore import APP, HERE, ROOT, SPIN, cpu, hash_file, measure_process, validate

SWITCH = 'UsbSharp.WinUsb.UseThreadPoolIo'
PLAN = json.loads((HERE / 'formal-plan.json').read_bytes())


def collect(dest, dotnet, native):
    files = [APP, native, APP.with_suffix('.deps.json'),
             *(APP.with_name(n) for n in ('UsbSharp.dll', 'LibUsbDotNet.dll', 'UsbSharp.Benchmarks.dll'))]
    config = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    config['runtimeOptions']['configProperties'].update({SPIN: PLAN['spinLimit'], SWITCH: True})
    header = dict(utc=datetime.now(timezone.utc).isoformat(), plan=PLAN, config=config,
                  sha256={p.name: hash_file(p) for p in files})
    with TemporaryDirectory() as tmp, dest.open('x', encoding='utf8') as log:
        cfg = Path(tmp) / 'public.runtimeconfig.json'
        cfg.write_text(json.dumps(config), 'utf8')
        print(json.dumps(header), file=log, flush=True)
        for block, order in enumerate(PLAN['orders'], 1):
            for label in order:
                arm = 'I' if label == 'U' else 'L'
                for row in measure_process(dotnet, native, cfg, 'public', block, arm):
                    validate(row, header, 'public')
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                    if row['hot']:
                        print(block, label, round(cpu(row['result']), 2), flush=True)
        if {p.name: hash_file(p) for p in files} != header['sha256']:
            raise ValueError('Build changed during the run')


def summarize(dest):
    header, *rows = map(json.loads, dest.read_bytes().splitlines())
    props = header['config']['runtimeOptions']['configProperties']
    expected = [(i, ('I' if x == 'U' else 'L'), hot) for i, order in enumerate(PLAN['orders'], 1)
                for x in order for hot in (False, True)]
    if (header['plan'] != PLAN or props[SWITCH] is not True or props[SPIN] != PLAN['spinLimit'] or
            [(r['block'], r['arm'], r['hot']) for r in rows] != expected):
        raise ValueError('Configuration, schedule or window count differs from the frozen plan')
    for row in rows:
        validate(row, header, 'public')
        if row['runtime'] != rows[0]['runtime'] or row['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Workload or runtime changed')
    if any(w['pid'] != h['pid'] for w, h in zip(rows[::2], rows[1::2])):
        raise ValueError('Warm and hot windows are not from the same process')
    hot = {(r['block'], r['arm']): r['result'] for r in rows if r['hot']}
    blocks = range(1, len(PLAN['orders']) + 1)
    ratios = [cpu(hot[b, 'L']) / cpu(hot[b, 'I']) for b in blocks]
    for name, arm in [('UsbSharp', 'I'), ('LibUsbDotNet', 'L')]:
        sample = [hot[b, arm] for b in blocks]
        print(name, 'CPU us, B/transfer, FPS, P99 ms, drain ms:',
              *(round(median(f(r) for r in sample), 4) for f in (cpu,
                lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers'], lambda r:r['FramesPerSecond'],
                lambda r:r['RxP99Milliseconds'], lambda r:r['DrainMilliseconds'])))
    lower = sorted(ratios)[PLAN['lowerBoundOrder'] - 1]
    print('Paired CPU efficiency ratios:', [round(x, 4) for x in ratios])
    print('Median, lower order statistic, threshold, decision:', round(median(ratios),4), round(lower,4),
          PLAN['threshold'], 'PASS' if lower >= PLAN['threshold'] else 'NOT ESTABLISHED')
    print('Met threshold:', sum(x >= PLAN['threshold'] for x in ratios), '/', len(ratios))
    print('Hot transfers:', sum(r['WindowTransfers'] for r in hot.values()), 'all verified frames:',
          sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--native', type=Path, default=ROOT/'artifacts/libusb-c/libusb-1.0.dll')
    args = parser.parse_args()
    if args.collect:
        collect(args.file, args.dotnet, args.native)
    summarize(args.file)
