"""Validate the frozen crossover schedule and compare hot windows at block level."""
import json
import math
import random
import sys
from pathlib import Path
from statistics import mean, median, quantiles

DIRECTORY = Path(__file__).resolve().parent
sys.path.insert(0, str(DIRECTORY.parent))
from summarize import metrics, previous, verify_dlls


def read_blocks(path, schedule):
    rows = [json.loads(line) for line in path.read_text(encoding='utf-8-sig').splitlines()]
    if len(schedule) != 48 or any(sorted(schedule[i:i+8]) != ['ABBA'] * 4 + ['BAAB'] * 4 for i in range(0, 48, 8)):
        raise ValueError('Expected four ABBA and four BAAB blocks per eight blocks')
    expected = [(block, seq, slot, 'base' if letter == 'A' else 'candidate', rnd)
                for block, seq in enumerate(schedule, 1) for slot, letter in enumerate(seq, 1) for rnd in (1, 2)]
    observed = [(r['pair'], r['sequence'], r['position'], r['arm'], r['result']['round']) for r in rows]
    if observed != expected:
        raise ValueError('Incomplete windows or execution order differs from plan')
    if len({(r['runnerSha256'], r['sdk'], r['result']['frequency'], r['result']['bytes'], r['result']['version'])
            for r in rows}) != 1:
        raise ValueError('Inconsistent runner, SDK, clock, replies or firmware')
    dlls = {arm: {r['result']['sha256'] for r in rows if r['arm'] == arm} for arm in ('base', 'candidate')}
    verify_dlls(dlls, previous(DIRECTORY.parent.parent / 'out-write/run.zip'))
    windows = {}
    for row in rows:
        r = row['result']
        if (r['mode'], r['depth'], r['validated']) != ('session', 1, 2048):
            raise ValueError('Unexpected workload, depth or response count')
        m = metrics(r)
        out = r['sumOutTicks']
        after = r['sumRoundTripTicks'] - r['sumWaitTicks'] - out
        if out <= 0 or after < 0:
            raise ValueError('Invalid OUT or post-read duration')
        scale = 1_000_000 / (r['validated'] * r['frequency'])
        m['out_us'], m['after_read_us'] = out * scale, after * scale
        if not math.isclose(m.pop('rest_of_rtt'), m['out_us'] + m['after_read_us']):
            raise ValueError('Split durations do not sum to the recorded remainder')
        if r['round'] == 2:
            windows.setdefault((row['pair'], row['arm']), []).append(m)
    print('verified responses:', sum(r['result']['validated'] for r in rows))
    groups = {'ABBA': [], 'BAAB': []}
    for i, seq in enumerate(schedule, 1):
        a, b = windows[i, 'base'], windows[i, 'candidate']
        # Every verified window has the same number of queries. Combine elapsed times, not rates.
        d = {k: mean(w[k] for w in b) - mean(w[k] for w in a) for k in a[0] if k != 'queries_per_s'}
        d['throughput_pct'] = 100 * (mean(w['total_us'] for w in a) / mean(w['total_us'] for w in b) - 1)
        groups[seq].append(d)
    return groups


def report(groups, plan):
    all_blocks = groups['ABBA'] + groups['BAAB']
    for label, blocks in [('all', all_blocks), *groups.items()]:
        print(f'\n{label}: {len(blocks)} blocks, median delta (positive/equal/negative)')
        for metric in blocks[0]:
            values = [b[metric] for b in blocks]
            print(f'{metric:17} {median(values):9.4f}', sum(v > 0 for v in values), values.count(0), sum(v < 0 for v in values))
        print('blocks with larger absolute OUT than post-read delta:',
              sum(abs(b['out_us']) > abs(b['after_read_us']) for b in blocks))
    strata = [[b['throughput_pct'] for b in blocks] for blocks in groups.values()]
    rng = random.Random(plan['bootstrapSeed'])
    samples = [median([v for values in strata for v in rng.choices(values, k=len(values))])
               for _ in range(plan['bootstrapSamples'])]
    cutoffs = quantiles(samples, n=100, method='inclusive')
    tail = round(100 * (1 - plan['confidence']))
    lower, upper = cutoffs[tail - 1], cutoffs[100 - tail - 1]
    margin = plan['throughputMarginPct']
    decision = 'pass' if lower >= margin else 'exceeds margin' if upper < margin else 'inconclusive'
    print(f'\nThroughput lower/upper one-sided bounds: {lower:.4f}% / {upper:.4f}%; margin {margin}%; {decision}')


if __name__ == '__main__':
    plan = json.loads((DIRECTORY / 'plan.json').read_text())
    report(read_blocks(Path(sys.argv[1]) if len(sys.argv) > 1 else DIRECTORY / 'windows.jsonl', plan['schedule']), plan)
