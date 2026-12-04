"""Summarize the six paired depth-one windows (CPython standard library)."""
import json
import math
import statistics
import sys
from pathlib import Path
from zipfile import ZipFile


def p99(values):
    return sorted(values)[math.ceil(0.99 * len(values)) - 1]


def summarize(rows, frequency):
    us = 1_000_000 / frequency
    def interval(start, end, stat=p99):
        return stat([r[end] - r[start] for r in rows]) * us

    return dict(count=len(rows), out50=interval('writeStart', 'writeEnd', statistics.median),
                out99=interval('writeStart', 'writeEnd'), toResume50=interval('publishStart', 'resume', statistics.median),
                toResume99=interval('publishStart', 'resume'), afterWrite99=interval('writeEnd', 'consumer'),
                publish99=interval('publishStart', 'publishEnd'), consume99=interval('resume', 'consumer'),
                return99=interval('consumer', 'returned'), trip99=interval('writeStart', 'returned'),
                outMean=interval('writeStart', 'writeEnd', statistics.mean), afterWriteMean=interval('writeEnd', 'consumer', statistics.mean),
                totalMean=interval('writeStart', 'returned', statistics.mean),
                lock99=(interval('lockStart', 'lockAcquired') if all(r['lockStart'] >= 0 for r in rows) else None))


def main(path):
    windows = {}
    seen = set()
    totals = {}
    with ZipFile(path) as archive:
        for name in archive.namelist():
            with archive.open(name) as log:
                meta = json.loads(next(log))
                key = meta['pair'], meta['build'], meta['round']
                assert key not in seen
                seen.add(key)
                rows = [dict(zip(meta['fields'], json.loads(line), strict=True)) for line in log]
            assert len(rows) == meta['samples'] == 2048
            if meta['round'] != 2:
                continue
            groups = windows[key[:2]] = {}
            for group, values in [('all', rows), ('ready', [r for r in rows if r['ready']]),
                                  ('suspended', [r for r in rows if not r['ready']])]:
                groups[group] = summarize(values, meta['frequency'])
                groups[group]['share'] = len(values) * 100 / len(rows)
            total = totals.setdefault(key[1], dict(ready=0, suspended=0, inline=0, registeredAfterPublish=0,
                                                   lockOver10us=0, lockOver10usInTail=0, tail=0, tailOut=0, samples=0))
            tripCutoff = p99([r['returned'] - r['writeStart'] for r in rows])
            for r in rows:
                tail = r['returned'] - r['writeStart'] >= tripCutoff
                out = r['writeEnd'] - r['writeStart']
                slowLock = (r['lockAcquired'] - r['lockStart']) * 1_000_000 > 10 * meta['frequency']
                total['samples'] += 1
                total['ready' if r['ready'] else 'suspended'] += 1
                total['inline'] += r['inline']
                total['registeredAfterPublish'] += not r['ready'] and r['register'] >= r['publishStart']
                total['lockOver10us'] += slowLock
                total['lockOver10usInTail'] += tail and slowLock
                total['tail'] += tail
                total['tailOut'] += tail and out * 2 > r['returned'] - r['writeStart']
    assert seen == {(pair, build, round_) for pair in range(1, 7) for build in ('base','candidate') for round_ in (1,2)}
    print(totals)
    for group in ('all', 'ready', 'suspended'):
        print('\n', group, 'base, candidate, paired difference, candidate higher')
        for metric in windows[1, 'base'][group]:
            base = [windows[pair, 'base'][group][metric] for pair in range(1,7)]
            candidate = [windows[pair, 'candidate'][group][metric] for pair in range(1,7)]
            if None in base or None in candidate:
                print(metric, 'candidate', statistics.median(candidate) if None not in candidate else None)
                continue
            diffs = [b-a for a,b in zip(base, candidate)]
            print(metric, *(round(x, 3) for x in map(statistics.median, (base, candidate, diffs))), sum(x>0 for x in diffs))


if __name__ == '__main__':
    main(Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).with_name('timings.zip'))
