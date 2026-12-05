"""Interleaved fixed-consumer comparisons with separate diagnostic windows."""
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
HIT_ORDERS = ['FHD', 'HDF', 'DFH', 'DHF', 'HFD', 'FDH', 'FH', 'HF']


# Each path occupies every position twice; each ordered pair of successive arms occurs twice.
INDEX_ORDERS = ['FHDI', 'HIFD', 'IDHF', 'DFIH', 'IDHF', 'DFIH', 'FHDI', 'HIFD', 'HI', 'IH']


def layout(experiment):
    if experiment == 'indexed': return INDEX_ORDERS, 'FHID', 8
    if experiment == 'hit': return HIT_ORDERS, 'FHD', 6
    return ORDERS, 'BFD', 6


def collect(path, experiment):
    orders, _, main_count = layout(experiment)
    config = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    config['runtimeOptions']['configProperties'][KEY] = 0
    header = dict(utc=datetime.now(timezone.utc).isoformat(), orders=orders, delivery=RECEIPT,
                  config=config, sha256=snapshot())
    with TemporaryDirectory() as directory, path.open('x', encoding='utf8') as log:
        cfg = Path(directory) / 'zero.runtimeconfig.json'
        cfg.write_text(json.dumps(config), encoding='utf8')
        print(json.dumps(header), file=log, flush=True)
        for block, order in enumerate(orders, 1):
            for arm in order:
                for row in run(arm, cfg, block, header, probe_tid=(order == 'F'), probe_polls=(experiment != 'fixed' and block > main_count)):
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                    if row['hot']: print(block, arm, round(cpu(row['result']), 3), flush=True)
        if snapshot() != header['sha256']: raise ValueError('Build changed during collection')


def summarize(path, experiment):
    orders, arms, main_count = layout(experiment)
    main = range(1, main_count + 1)
    wait_hit = experiment != 'fixed'
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    expected = [(i, arm, hot) for i, order in enumerate(orders, 1) for arm in order for hot in (False, True)]
    if (header['orders'] != orders or header['delivery'] != RECEIPT or header['config']['runtimeOptions']['configProperties'][KEY] != 0
            or [(r['block'], r['arm'], r['hot']) for r in rows] != expected):
        raise ValueError('Wrong schedule, delivery or spin')
    results = {}
    hot_counts = {}
    for r in rows:
        check(r, header)
        if r['result']['Workload'] != rows[0]['result']['Workload'] or r['runtime'] != rows[0]['runtime']:
            raise ValueError('Workload or runtime changed')
        diag = r['block'] > main_count
        if (('consumer' in r) != (diag and not wait_hit) or ('polls' in r) != (diag and wait_hit)):
            raise ValueError('Diagnostic window mismatch')
        if diag and wait_hit:
            counts = r['polls']
            if (counts['Transfers'] != r['result']['WindowTransfers'] or counts['Polls'] <= 0 or counts['Skipped'] < 0
                    or (r['arm'] == 'F') != (counts['Skipped'] == 0)):
                raise ValueError('Inconsistent polling counters')
            if r['hot']: hot_counts[r['block'], r['arm']] = counts
        elif diag:
            tid = r['consumer']
            if tid['Tid'] <= 0 or tid['Checks'] <= 2: raise ValueError('Invalid consumer TID')
            print('TID diagnostic', r['pid'], r['hot'], tid)
        elif r['hot']:
            results[r['block'], r['arm']] = r['result']
    if any(a['pid'] != b['pid'] for a,b in zip(rows[::2], rows[1::2])): raise ValueError('PID changed')
    for arm in arms:
        windows = [results[i, arm] for i in main]
        print(arm, 'CPU us/transfer, frames/s, P99 ms, drain ms, B/transfer',
              *(round(median(fn(r) for r in windows), 4) for fn in (cpu, lambda r:r['FramesPerSecond'],
                lambda r:r['RxP99Milliseconds'], lambda r:r['DrainMilliseconds'], lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers'])))
    baseline, candidate, control = arms[0], arms[-2], arms[-1]
    comparisons = [(f'{baseline}-{candidate}', baseline, candidate, lambda a,b:a-b)]
    if experiment == 'indexed':
        comparisons.append(('H-I', 'H', 'I', lambda a,b:a-b))
        comparisons.append(('D/F', control, baseline, lambda d,f:d/f))
    comparisons.extend([(f'{control}/{candidate}', control, candidate, lambda d,c:d/c),
                        (f'{candidate}-{control}/1.5', candidate, control, lambda c,d:c-d/1.5)])
    for label, left, right, calculate in comparisons:
        values = [calculate(cpu(results[i,left]),cpu(results[i,right])) for i in main]
        print(label, [round(v,4) for v in values], 'median', round(median(values),4))
    if wait_hit:
        for metric in ('RxP99Milliseconds', 'DrainMilliseconds', 'FramesPerSecond'):
            differences = [results[i,candidate][metric] - results[i,baseline][metric] for i in main]
            print(f'{candidate}-{baseline}', metric, [round(v,4) for v in differences], 'median', round(median(differences),4))
        for arm in orders[-2]:
            counts = [hot_counts[i,arm] for i in (main_count + 1, main_count + 2)]
            n = sum(c['Transfers'] for c in counts)
            for metric in ('Polls', 'Skipped'):
                value = sum(c[metric] for c in counts)
                print(arm, metric, value, 'per 10k', round(10000 * value / n, 2), 'transfers', n)
    print('main transfers', sum(r['WindowTransfers'] for r in results.values()),
          'verified frames incl. warmup and diagnostics', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('path', type=Path)
    parser.add_argument('--collect', action='store_true')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--wait-hit', dest='experiment', action='store_const', const='hit')
    mode.add_argument('--indexed-hit', dest='experiment', action='store_const', const='indexed')
    parser.set_defaults(experiment='fixed')
    args = parser.parse_args()
    if args.collect: collect(args.path, args.experiment)
    summarize(args.path, args.experiment)
