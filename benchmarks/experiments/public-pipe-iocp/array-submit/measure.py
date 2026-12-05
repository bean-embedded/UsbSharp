"""Measure the public IOCP backend against the #82 binary and LibUsbDotNet."""
import argparse
import json
import sys
from datetime import datetime, timezone
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import explore

ORDERS = ('ABC', 'BCA', 'CAB', 'CBA', 'BAC', 'ACB')
NAME = 'UsbSharp.LibUsbDotNetComparison.dll'
REFERENCE = json.loads((HERE.parent / 'acceptance.jsonl').read_bytes().splitlines()[0])['sha256']
SWITCH = 'UsbSharp.WinUsb.UseThreadPoolIo'


def fingerprints(folder, native):
    return {name: explore.hash_file(native if name == native.name else folder / name) for name in REFERENCE}


def collect(file, baseline, candidate, dotnet, native):
    identities = {variant: fingerprints(folder, native) for variant, folder in [('A', baseline), ('B', candidate)]}
    if identities['A'] != REFERENCE or [k for k in REFERENCE if identities['B'][k] != REFERENCE[k]] != ['UsbSharp.dll']:
        raise ValueError('Expected the #82 baseline and a change to UsbSharp.dll only')
    config = json.loads((baseline / NAME).with_suffix('.runtimeconfig.json').read_bytes())
    config['runtimeOptions']['configProperties'].update({explore.SPIN: 0, SWITCH: True})
    with TemporaryDirectory() as tmp, file.open('x', encoding='utf8') as output:
        cfg = Path(tmp) / 'iocp.runtimeconfig.json'
        cfg.write_text(json.dumps(config), 'utf8')
        print(json.dumps(dict(orders=ORDERS, sha256=[identities['A'], identities['B']], config=config, utc=datetime.now(timezone.utc).isoformat())), file=output)
        for block, order in enumerate(ORDERS, 1):
            for variant in order:
                explore.APP = (candidate if variant == 'B' else baseline) / NAME
                arm = 'L' if variant == 'C' else 'I'
                for row in explore.measure_process(dotnet, native, cfg, 'public', block, arm):
                    explore.validate(row, {'sha256': identities['B' if variant == 'B' else 'A']}, 'public')
                    print(json.dumps(dict(variant=variant, **row), ensure_ascii=False), file=output, flush=True)
                    if row['hot']:
                        print(block, variant, round(explore.cpu(row['result']), 3), flush=True)
        if fingerprints(baseline, native) != identities['A'] or fingerprints(candidate, native) != identities['B']:
            raise ValueError('A measured binary changed')


def report(file):
    head, *rows = map(json.loads, file.read_bytes().splitlines())
    props = head['config']['runtimeOptions']['configProperties']
    if head['orders'] != list(ORDERS) or head['sha256'][0] != REFERENCE or props[SWITCH] is not True or props[explore.SPIN] != 0:
        raise ValueError('Unexpected header')
    if [k for k in REFERENCE if head['sha256'][1][k] != REFERENCE[k]] != ['UsbSharp.dll']:
        raise ValueError('Unexpected assembly change')
    expected = [(block, variant, hot) for block, order in enumerate(ORDERS, 1)
                for variant in order for hot in (False, True)]
    if expected != [(r['block'], r['variant'], r['hot']) for r in rows]:
        raise ValueError('Missing or out-of-order windows')
    for row in rows:
        expected_arm = 'L' if row['variant'] == 'C' else 'I'
        if (row['arm'] != expected_arm or row['runtime'] != rows[0]['runtime'] or
                row['result']['Workload'] != rows[0]['result']['Workload']):
            raise ValueError('Workload, backend or runtime changed')
        identity = head['sha256'][1 if row['variant'] == 'B' else 0]
        explore.validate(row, {'sha256': identity}, 'public')
    if any(warm['pid'] != hot['pid'] for warm, hot in zip(rows[::2], rows[1::2])):
        raise ValueError('Warm/hot process mismatch')

    hot = {v: [row['result'] for row in rows if row['hot'] and row['variant'] == v] for v in 'ABC'}
    metrics = {
        'CPU': explore.cpu,
        'B/transfer': lambda r: r['ProcessAllocatedBytes'] / r['WindowTransfers'],
        'FPS': lambda r: r['FramesPerSecond'],
        'P99 ms': lambda r: r['RxP99Milliseconds'],
        'drain ms': lambda r: r['DrainMilliseconds'],
    }
    for name, metric in metrics.items():
        baseline, candidate, control = [[metric(row) for row in hot[v]] for v in 'ABC']
        diff = [new - old for old, new in zip(baseline, candidate)]
        print(name, 'A/B/C', *(round(median(values), 4) for values in (baseline, candidate, control)),
              'B-A', round(median(diff), 4), [round(d, 4) for d in diff])
    ratios = [explore.cpu(control) / explore.cpu(candidate) for candidate, control in zip(hot['B'], hot['C'])]
    print('LibUsbDotNet / candidate CPU', round(median(ratios), 4), [round(x, 4) for x in ratios])
    print('USB hot', sum(r['WindowTransfers'] for group in hot.values() for r in group),
          'all frames', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--candidate', type=Path)
    parser.add_argument('--native', type=Path)
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    if args.collect:
        if not all((args.baseline, args.candidate, args.native)):
            parser.error('--collect requires --baseline, --candidate and --native')
        collect(args.file, args.baseline, args.candidate, args.dotnet, args.native)
    report(args.file)
