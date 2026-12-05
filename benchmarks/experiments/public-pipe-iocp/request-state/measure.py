"""Paired measurements with the same #83 caller and only UsbSharp.dll replaced."""
import argparse
import json
import sys
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import explore

REFERENCE = json.loads((HERE.parent / 'array-submit/runs.jsonl').read_bytes().splitlines()[0])['sha256'][1]
ORDERS = ('AB', 'BA', 'BA', 'AB', 'AB', 'BA')
SWITCH = 'UsbSharp.WinUsb.UseThreadPoolIo'
NAME = explore.APP.name


def collect(args):
    directories = {'A': args.baseline, 'B': args.candidate}
    hashes = {arm: {name: explore.hash_file(args.native if name == args.native.name else directory / name)
                    for name in REFERENCE} for arm, directory in directories.items()}
    if hashes['A'] != REFERENCE or [key for key in REFERENCE if hashes['B'][key] != REFERENCE[key]] != ['UsbSharp.dll']:
        raise ValueError('Expected the #83 reference and a candidate with just the library replaced')
    cfg = json.loads((args.baseline / NAME).with_suffix('.runtimeconfig.json').read_bytes())
    cfg['runtimeOptions']['configProperties'].update({explore.SPIN: 0, SWITCH: True})
    with TemporaryDirectory() as tmp, args.file.open('x', encoding='utf8') as output:
        runtimeconfig = Path(tmp) / 'iocp.runtimeconfig.json'
        runtimeconfig.write_text(json.dumps(cfg), 'utf8')
        print(json.dumps(dict(orders=ORDERS, sha256=hashes, config=cfg)), file=output)
        for block, order in enumerate(ORDERS, 1):
            for arm in order:
                explore.APP = directories[arm] / NAME
                for row in explore.measure_process(args.dotnet, args.native, runtimeconfig, 'public', block, 'I'):
                    explore.validate(row, {'sha256': hashes[arm]}, 'public')
                    print(json.dumps(dict(variant=arm, **row), ensure_ascii=False), file=output, flush=True)
                    if row['hot']:
                        print(block, arm, round(explore.cpu(row['result']), 3), flush=True)


def report(file):
    header, *rows = map(json.loads, file.read_bytes().splitlines())
    props = header['config']['runtimeOptions']['configProperties']
    if (header['orders'] != list(ORDERS) or props[SWITCH] is not True or props[explore.SPIN] != 0 or
            header['sha256']['A'] != REFERENCE or [k for k in REFERENCE if header['sha256']['B'][k] != REFERENCE[k]] != ['UsbSharp.dll']):
        raise ValueError('Unexpected experiment header')
    expected = [(i, a, h) for i, order in enumerate(ORDERS, 1) for a in order for h in (False, True)]
    if [(r['block'], r['variant'], r['hot']) for r in rows] != expected:
        raise ValueError('Incomplete or reordered capture')
    for row in rows:
        explore.validate(row, {'sha256': header['sha256'][row['variant']]}, 'public')
        if row['arm'] != 'I' or row['runtime'] != rows[0]['runtime'] or row['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Workload or runtime changed')
    if any(w['pid'] != h['pid'] for w,h in zip(rows[::2],rows[1::2])):
        raise ValueError('Warm and hot windows must share a process')
    groups = {arm: [r['result'] for r in rows if r['variant'] == arm and r['hot']] for arm in 'AB'}
    for name, metric in {'CPU': explore.cpu, 'B/USB': lambda r: r['ProcessAllocatedBytes']/r['WindowTransfers'],
                         'FPS': lambda r: r['FramesPerSecond'], 'P99 ms': lambda r: r['RxP99Milliseconds'],
                         'Drain ms': lambda r: r['DrainMilliseconds']}.items():
        a,b = [[metric(r) for r in groups[arm]] for arm in 'AB']
        delta = [y-x for x,y in zip(a,b)]
        print(name, *(round(median(x),4) for x in (a,b,delta)), [round(x,4) for x in delta])
    print('Hot USB', sum(r['WindowTransfers'] for g in groups.values() for r in g),
          'all frames', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--candidate', type=Path)
    parser.add_argument('--native', type=Path)
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    if args.candidate:
        collect(args)
    report(args.file)
