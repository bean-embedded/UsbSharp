"""Recompute the depth-one paired means using the Python standard library."""
import json
import math
import sys
from pathlib import Path
from statistics import median
from zipfile import ZipFile


STAGES = ('outside_rtt', 'wait_for_block', 'rest_of_rtt')


def metrics(r):
    window = r['windowTicks']
    trip = r['sumRoundTripTicks']
    wait = r['sumWaitTicks']
    n = r['validated']
    parts = (window - trip, wait, trip - wait)
    assert n == 2048 and r['mode'] == 'session' and r['depth'] == 1
    assert min(parts) >= 0 and sum(parts) == window
    scale = 1_000_000 / (n * r['frequency'])
    total = window * scale
    # GetElapsedTime reports whole 100 ns units; allow one such unit per window.
    assert abs(total - 1_000_000 / r['exchangesPerSecond']) < .101 / n
    return {**dict(zip(STAGES, (v * scale for v in parts))), 'total_us': total,
            'queries_per_s': r['exchangesPerSecond'], 'rtt_p99_us': 1000 * r['roundTripP99Ms'],
            'bytes_per_query': r['bytesPerExchange']}


def previous(capture):
    with ZipFile(capture) as z:
        rows = [json.loads(line) for line in z.read('windows.jsonl').splitlines()]
    return {arm: {r['result']['sha256'] for r in rows if r['arm'] == key}
            for arm, key in [('base', 'bp'), ('candidate', 'cp')]}


def verify_dlls(actual, expected):
    for arm in ('base', 'candidate'):
        if len(expected[arm]) != 1 or actual[arm] != expected[arm]:
            raise ValueError(f'{arm} DLL SHA-256 mismatch: expected {expected[arm]}, got {actual[arm]}')
    if actual['base'] == actual['candidate']:
        raise ValueError('baseline and candidate DLLs are identical')


def summarize(path, previous_dlls):
    rows = [json.loads(line) for line in path.read_text(encoding='utf-8-sig').splitlines()]
    order = [(i, arm, rnd) for i in range(1, 25)
             for arm in (('base', 'candidate') if i % 2 else ('candidate', 'base')) for rnd in (1, 2)]
    assert [(r['pair'], r['arm'], r['result']['round']) for r in rows] == order
    assert all(len({r[field] for r in rows}) == 1 for field in ('runnerSha256', 'sdk'))
    assert all(len({r['result'][field] for r in rows}) == 1 for field in ('frequency', 'version', 'bytes'))
    dlls = {arm: {r['result']['sha256'] for r in rows if r['arm'] == arm} for arm in ('base', 'candidate')}
    verify_dlls(dlls, previous_dlls)
    print('validated replies:', sum(r['result']['validated'] for r in rows))
    windows = {(r['pair'], r['arm'], r['result']['round']): metrics(r['result']) for r in rows}
    pairs = {}
    for pair in range(1, 25):
        base, candidate = (windows[pair, arm, 2] for arm in ('base', 'candidate'))
        d = {k: candidate[k] - base[k] for k in base}
        d['throughput_pct'] = 100 * d['queries_per_s'] / base['queries_per_s']
        assert math.isclose(sum(d[s] for s in STAGES), d['total_us'], abs_tol=1e-9)
        pairs[pair] = d
    for group, ids in [('all', list(pairs)), ('candidate slower', [i for i in pairs if pairs[i]['queries_per_s'] < 0]),
                       ('candidate faster', [i for i in pairs if pairs[i]['queries_per_s'] > 0]),
                       ('baseline first', list(range(1, 25, 2))), ('candidate first', list(range(2, 25, 2)))]:
        print(f'\n{group}: {len(ids)} pairs')
        if not ids:
            continue
        for key in pairs[1]:
            values = [pairs[i][key] for i in ids]
            print(f'{key:18s} median {median(values):9.4f}   +/0/-',
                  sum(v > 0 for v in values), values.count(0), sum(v < 0 for v in values))
        print('largest component delta (strict, excluding ties)',
              {s: sum(all(pairs[i][s] > pairs[i][t] for t in STAGES if t != s) for i in ids) for s in STAGES})
    return pairs


if __name__ == '__main__':
    directory = Path(__file__).resolve().parent
    summarize(Path(sys.argv[1]) if len(sys.argv) > 1 else directory / 'windows.jsonl',
              previous(directory.parent / 'out-write/run.zip'))
