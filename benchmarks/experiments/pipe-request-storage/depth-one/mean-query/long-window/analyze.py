"""Recompute a long-window calibration or the subsequent frozen noninferiority test."""
import argparse
import json
import math
import random
from collections import defaultdict
from pathlib import Path
from statistics import mean, median, quantiles
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent


def reference():
    rows = [json.loads(line) for line in (HERE.parent / 'crossover/windows.jsonl').read_bytes().splitlines()]
    hashes = {}
    for arm in ('base', 'candidate'):
        values = {r['result']['sha256'] for r in rows if r['arm'] == arm}
        if len(values) != 1:
            raise ValueError(f'Ambiguous {arm} reference')
        hashes[arm] = values.pop()
    return hashes, rows[0]['result']['version']


def read_capture(path, expected):
    with ZipFile(path) as z:
        if json.loads(z.read('plan.json')) != expected:
            raise ValueError('Capture differs from the frozen plan')
        rows = [json.loads(line) for line in z.read('windows.jsonl').splitlines()]
    schedule = expected['schedule']
    if not schedule or any(sorted(schedule[i:i+8]) != ['ABBA']*4 + ['BAAB']*4 for i in range(0, len(schedule), 8)):
        raise ValueError('Unbalanced schedule')
    order = [(block, slot, label, rnd) for block, seq in enumerate(schedule, 1)
             for slot, label in enumerate(seq, 1) for rnd in (1, 2)]
    if order != [(r['block'], r['position'], r['label'], r['result']['round']) for r in rows]:
        raise ValueError('Missing, duplicate or mislabelled window')
    metadata = {(r['sdk'], r['runnerSha256'], r['result']['frequency']) for r in rows}
    if len(metadata) != 1:
        raise ValueError('Inconsistent SDK, runner or clock')
    sdk, runner, frequency = metadata.pop()
    hashes, firmware = reference()
    if expected['phase'] == 'formal' and (runner != expected['runnerSha256'] or sdk != expected['sdk']):
        raise ValueError('Caller or SDK differs from calibration')
    hot = defaultdict(lambda: defaultdict(list))
    for row in rows:
        r = row['result']
        arm = 'candidate' if expected['phase'] == 'formal' and row['label'] == 'B' else 'base'
        n = expected['hotQueries'] if r['round'] == 2 else expected['warmQueries']
        if row['arm'] != arm or r['sha256'] != hashes[arm] or r['version'] != firmware:
            raise ValueError('Wrong library or firmware')
        if (r['mode'], r['depth'], r['validated'], r['bytes']) != ('session', 1, n, n*42):
            raise ValueError('Wrong workload or response count')
        if not (0 < r['sumOutTicks'] <= r['sumOutTicks'] + r['sumWaitTicks'] <= r['sumRoundTripTicks'] <= r['windowTicks']):
            raise ValueError('Invalid timing boundaries')
        if frequency <= 0 or abs(r['windowTicks']/frequency - n/r['exchangesPerSecond']) > 1.01e-7:
            raise ValueError('Throughput disagrees with elapsed ticks')
        if r['round'] == 2:
            hot[row['block']][row['label']].append(r)
    diffs = defaultdict(list)
    alloc, p99, durations = [], [], []
    for block, seq in enumerate(schedule, 1):
        a, b = hot[block]['A'], hot[block]['B']
        diffs[seq].append(100*(sum(w['windowTicks'] for w in a)/sum(w['windowTicks'] for w in b)-1))
        alloc.append(mean(w['bytesPerExchange'] for w in b) - mean(w['bytesPerExchange'] for w in a))
        p99.append(1000*(mean(w['roundTripP99Ms'] for w in b) - mean(w['roundTripP99Ms'] for w in a)))
        durations.extend(w['windowTicks']/frequency for w in a+b)
    print('queries', sum(r['result']['validated'] for r in rows), 'windows', len(rows),
          'median hot seconds', round(median(durations), 4))
    print('median delta B/query', round(median(alloc), 4), 'lower groups', sum(d < 0 for d in alloc),
          'median delta RTT P99 us', round(median(p99), 3), 'higher groups', sum(d > 0 for d in p99))
    return diffs, runner, sdk


def interval(diffs, plan):
    rng = random.Random(plan['bootstrapSeed'])
    a, b = diffs['ABBA'], diffs['BAAB']
    resampled = [median(rng.choices(a, k=len(a)) + rng.choices(b, k=len(b))) for _ in range(plan['bootstrapSamples'])]
    bounds = quantiles(resampled, n=100, method='inclusive')
    return median(a+b), bounds[4], bounds[94]


def group_count(width, target, pilot_size):
    return max(8, 8*math.ceil(pilot_size*(width/target)**2/8))


def freeze(plan, n, runner, sdk, destination):
    seed = 661202
    rng = random.Random(seed)
    schedule = []
    for _ in range(n//8):
        batch = ['ABBA']*4 + ['BAAB']*4
        rng.shuffle(batch)
        schedule.extend(batch)
    formal = dict(plan, phase='formal', scheduleSeed=seed, schedule=schedule, runnerSha256=runner, sdk=sdk)
    with destination.open('x', encoding='utf-8') as output:
        output.write(json.dumps(formal, indent=2)+'\n')


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument('phase', choices=['calibration', 'formal'])
    args.add_argument('--capture', type=Path)
    args.add_argument('--plan', type=Path, help='Frozen plan corresponding to a repeat capture')
    args.add_argument('--freeze', type=Path, help='Write a fresh formal plan based on the full calibration')
    opt = args.parse_args()
    plan_path = opt.plan or HERE / (opt.phase+'.json')
    plan = json.loads(plan_path.read_text(encoding='utf-8'))
    if plan['phase'] != opt.phase:
        args.error('phase differs from the supplied plan')
    if opt.freeze and opt.phase != 'calibration':
        args.error('--freeze requires calibration')
    diffs, runner, sdk = read_capture(opt.capture or HERE / (opt.phase+'.zip'), plan)
    for seq in ('ABBA', 'BAAB'):
        ds = diffs[seq]
        print(seq, 'groups', len(ds), 'median %', round(median(ds), 4), 'higher/equal/lower',
              sum(v > 0 for v in ds), ds.count(0), sum(v < 0 for v in ds))
    point, low, high = interval(diffs, plan)
    print(f'throughput %: {point:.4f}, 95% one-sided lower/upper: {low:.4f}, {high:.4f}')
    if opt.phase == 'calibration':
        h = max(point-low, high-point)
        ideal = group_count(h, 1.0, len(plan['schedule']))
        chosen = max(32, group_count(h, .8, len(plan['schedule'])))
        print(f'width {h:.4f} pp, estimated groups for 1 pp: {ideal}, planned formal groups: {chosen}')
        if opt.freeze:
            freeze(plan, chosen, runner, sdk, opt.freeze)
    else:
        margin = plan['marginPct']
        print('formal decision:', 'pass' if low >= margin else 'exceeds margin' if high < margin else 'inconclusive')


if __name__ == '__main__':
    main()
