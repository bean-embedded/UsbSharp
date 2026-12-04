"""Validate the single-baseline capture and calculate the predeclared OUT position contrast."""
import json
import random
import sys
from pathlib import Path
from statistics import median, quantiles

HERE = Path(__file__).resolve().parent
BLOCKS = 48
QUERIES = 2048


def load(path):
    with path.open(encoding='utf-8-sig') as source:
        return [json.loads(line) for line in source]


def reference_identity(rows):
    identities = {(r['runnerSha256'], r['result']['sha256'], r['result']['version'])
                  for r in rows if r['arm'] == 'base'}
    if len(identities) != 1:
        raise ValueError('Ambiguous crossover baseline')
    return identities.pop()


def validate(rows, reference):
    expected = [(b, p, rnd) for b in range(1, BLOCKS + 1) for p in range(1, 5) for rnd in (1, 2)]
    observed = [(r['block'], r['position'], r['result']['round']) for r in rows]
    if observed != expected:
        raise ValueError('Missing, duplicate or out-of-order position or round')
    if len({(r['sdk'], r['result']['frequency'], r['result']['bytes']) for r in rows}) != 1:
        raise ValueError('Inconsistent SDK, clock or reply size')
    for row in rows:
        r = row['result']
        if (row['runnerSha256'], r['sha256'], r['version']) != reference:
            raise ValueError('Caller hash, baseline DLL hash or firmware differs from the crossover')
        if (r['mode'], r['depth'], r['validated']) != ('session', 1, QUERIES):
            raise ValueError('Wrong workload, depth or sample count')
        if (r['frequency'] <= 0 or r['sumOutTicks'] <= 0 or r['sumWaitTicks'] < 0 or
                not r['sumOutTicks'] + r['sumWaitTicks'] <= r['sumRoundTripTicks'] <= r['windowTicks']):
            raise ValueError('Invalid timing window')


def summarize(rows, block_key):
    windows = {(r[block_key], r['position']): r['result'] for r in rows if r['result']['round'] == 2}
    positions = [[] for _ in range(4)]
    contrasts = []
    for block in range(1, BLOCKS + 1):
        out = []
        for slot, values in enumerate(positions, 1):
            r = windows[block, slot]
            us = r['sumOutTicks'] * 1_000_000 / (r['frequency'] * r['validated'])
            out.append(us)
            values.append(us)
        contrasts.append(((out[1] + out[2]) - (out[0] + out[3])) / 2)
    print('median OUT us/query by position:', *(f'{median(v):.4f}' for v in positions))
    print('median middle minus ends:', f'{median(contrasts):.4f}', 'us/query; faster/equal/slower:',
          sum(d < 0 for d in contrasts), contrasts.count(0), sum(d > 0 for d in contrasts))
    return contrasts


if __name__ == '__main__':
    crossover = load(HERE.parent / 'crossover/windows.jsonl')
    capture = load(Path(sys.argv[1]) if len(sys.argv) > 1 else HERE / 'windows.jsonl')
    validate(capture, reference_identity(crossover))
    print('reference crossover')
    summarize(crossover, 'pair')
    print('single baseline;', sum(r['result']['validated'] for r in capture), 'replies verified')
    contrasts = summarize(capture, 'block')
    rng = random.Random(6604)
    samples = [median(rng.choices(contrasts, k=BLOCKS)) for _ in range(20_000)]
    bounds = quantiles(samples, n=40, method='inclusive')
    print(f'95% bootstrap interval: [{bounds[0]:.4f}, {bounds[-1]:.4f}] us/query')
