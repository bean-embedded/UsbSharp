"""Six interleaved triplets, followed by two separate fixed-thread diagnostics."""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
from statistics import median
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / 'session-task-delivery'))
from compare import APP, KEY, RECEIPT, check, cpu, run, snapshot

ORDERS = ['BFD', 'FDB', 'DBF', 'DFB', 'FBD', 'BDF', 'F', 'F']


def collect(path):
    config = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    config['runtimeOptions']['configProperties'][KEY] = 0
    header = dict(utc=datetime.now(timezone.utc).isoformat(), orders=ORDERS, delivery=RECEIPT,
                  config=config, sha256=snapshot())
    with TemporaryDirectory() as directory, path.open('x', encoding='utf8') as log:
        cfg = Path(directory) / 'zero.runtimeconfig.json'
        cfg.write_text(json.dumps(config), encoding='utf8')
        print(json.dumps(header), file=log, flush=True)
        for block, order in enumerate(ORDERS, 1):
            for arm in order:
                for row in run(arm, cfg, block, header, probe_tid=(order == 'F')):
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                    if row['hot']: print(block, arm, round(cpu(row['result']), 3), flush=True)
        if snapshot() != header['sha256']: raise ValueError('Build changed during collection')


def summarize(path):
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    expected = [(i, arm, hot) for i, order in enumerate(ORDERS, 1) for arm in order for hot in (False, True)]
    if (header['orders'] != ORDERS or header['delivery'] != RECEIPT or header['config']['runtimeOptions']['configProperties'][KEY] != 0
            or [(r['block'], r['arm'], r['hot']) for r in rows] != expected):
        raise ValueError('Wrong schedule, delivery or spin')
    results = {}
    for r in rows:
        check(r, header)
        if r['result']['Workload'] != rows[0]['result']['Workload'] or r['runtime'] != rows[0]['runtime']:
            raise ValueError('Workload or runtime changed')
        diag = r['block'] > 6
        if diag != ('consumer' in r): raise ValueError('Diagnostic window mismatch')
        if diag:
            tid = r['consumer']
            if tid['Tid'] <= 0 or tid['Checks'] <= 2: raise ValueError('Invalid consumer TID')
            print('TID diagnostic', r['pid'], r['hot'], tid)
        elif r['hot']:
            results[r['block'], r['arm']] = r['result']
    if any(a['pid'] != b['pid'] for a,b in zip(rows[::2], rows[1::2])): raise ValueError('PID changed')
    for arm in 'BFD':
        windows = [results[i, arm] for i in range(1, 7)]
        print(arm, 'CPU us/transfer, frames/s, P99 ms, drain ms, B/transfer',
              *(round(median(fn(r) for r in windows), 4) for fn in (cpu, lambda r:r['FramesPerSecond'],
                lambda r:r['RxP99Milliseconds'], lambda r:r['DrainMilliseconds'], lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers'])))
    for label, fn in [('B-F', lambda b,f,d:b-f), ('D/F', lambda b,f,d:d/f), ('F-D/1.5', lambda b,f,d:f-d/1.5)]:
        values = [fn(*(cpu(results[i, a]) for a in 'BFD')) for i in range(1, 7)]
        print(label, [round(v,4) for v in values], 'median', round(median(values),4))
    print('main transfers', sum(r['WindowTransfers'] for r in results.values()),
          'verified frames incl. warmup and diagnostics', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('path', type=Path)
    parser.add_argument('--collect', action='store_true')
    args = parser.parse_args()
    if args.collect: collect(args.path)
    summarize(args.path)
