"""Validate an OUT capture and summarize its hot windows (Python 3 standard library)."""
import json
import math
import sys
from collections import Counter, defaultdict
from pathlib import Path
from statistics import median
from zipfile import ZipFile


ORDERS = (('bp', 'cs', 'bs', 'cp'), ('cs', 'cp', 'bp', 'bs'),
          ('cp', 'bs', 'cs', 'bp'), ('bs', 'bp', 'cp', 'cs'))
STAGES = ('call_to_submit', 'submit_to_terminal', 'terminal_to_publish', 'publish_to_resume', 'out', 'after_out')


def segments(row):
    trip, _, _, submit, terminal, publish, resume, _ = row
    return (submit, terminal - submit, publish - terminal, resume - publish, resume, trip - resume)


def compare_windows(windows, left, right):
    for metric, scale in (('exchangesPerSecond', 1), ('roundTripP99Ms', 1000),
                          ('bytesPerExchange', 1), ('cpuMsPer10000', 1)):
        a = [windows[i, left, 2][metric] * scale for i in range(1, 25)]
        b = [windows[i, right, 2][metric] * scale for i in range(1, 25)]
        diffs = [y - x for x, y in zip(a, b, strict=True)]
        print(left, right, metric, 'base/candidate/paired delta', *(round(median(v), 3) for v in (a, b, diffs)),
              'positive/equal/negative', sum(v > 0 for v in diffs), diffs.count(0), sum(v < 0 for v in diffs))


def summarize(archive):
    manifest = json.loads(archive.read('manifest.json'))
    frequency = manifest['frequency']
    assert manifest['runner']['bp'] == manifest['runner']['cp'] and frequency > 0
    windows, indices, hashes = {}, {}, defaultdict(set)
    counts, winners, excess = defaultdict(Counter), defaultdict(Counter), defaultdict(list)
    firmware = set()
    for line in archive.read('windows.jsonl').splitlines():
        entry = json.loads(line)
        pair, arm, r = entry['pair'], entry['arm'], entry['result']
        key = pair, arm, r['round']
        assert key not in windows and ORDERS[(pair - 1) % 4][entry['position'] - 1] == arm
        assert (r['mode'], r['depth'], r['validated']) == ('session', 1, 2048)
        windows[key] = r
        hashes[arm].add(r['sha256'])
        firmware.add(r['version'])
        if not arm.endswith('s'):
            continue
        rows = [json.loads(line) for line in archive.read(f'{pair}-{arm}/{r["round"]}.jsonl').splitlines()]
        assert len(rows) == r['validated'] and all(len(row) in (1, 8) and row[0] > 0 for row in rows)
        selected = [i for i, row in enumerate(rows) if len(row) == 8]
        assert [i // 8 for i in selected] == list(range(256))
        indices[key] = selected
        cutoff = sorted(row[0] for row in rows)[math.ceil(len(rows) * .99) - 1]
        assert math.isclose(cutoff * 1000 / frequency, r['roundTripP99Ms'])
        last_end = 0
        for i in selected:
            trip, immediate, start, submit, terminal, publish, resume, confirmed = rows[i]
            assert immediate in (0, 1) and terminal == (submit if immediate else confirmed)
            assert start > last_end and 0 <= submit <= confirmed <= publish <= resume <= trip
            last_end = start + trip
        if r['round'] != 2:
            continue
        counts[arm]['population_tail'] += sum(row[0] >= cutoff for row in rows)
        for mode in (0, 1):
            samples = [rows[i] for i in selected if rows[i][1] == mode]
            ordinary = [segments(row) for row in samples if row[0] < cutoff]
            tail = [segments(row) for row in samples if row[0] >= cutoff]
            k = arm, ('immediate' if mode else 'pending')
            counts[k].update(samples=len(samples), tail=len(tail), windows_with_tail=bool(tail))
            if not tail or not ordinary:
                continue
            typical = [median(v) for v in zip(*ordinary)]
            diffs = [[value - ref for value, ref in zip(t, typical)] for t in tail]
            for d in diffs:
                largest = [name for name, v in zip(STAGES[:4], d[:4]) if v == max(d[:4])]
                winners[k][largest[0] if len(largest) == 1 else 'tie'] += 1
                counts[k]['out_gt_after'] += d[4] > d[5]
                counts[k]['out_eq_after'] += d[4] == d[5]
            excess[k].append([median(v) * 1_000_000 / frequency for v in zip(*diffs)])
    assert set(windows) == {(p, a, r) for p in range(1, 25) for a in ORDERS[0] for r in (1, 2)}
    assert all(indices[p, 'bs', r] == indices[p, 'cs', r] for p in range(1, 25) for r in (1, 2))
    assert len(firmware) == 1 and all(len(v) == 1 for v in hashes.values())
    print('validated', sum(r['validated'] for r in windows.values()), 'firmware', firmware, 'DLL hashes', dict(hashes))
    for left, right in (('bp', 'cp'), ('bs', 'cs')):
        compare_windows(windows, left, right)
    for arm in ('bs', 'cs'):
        print(arm, 'all tail queries', counts[arm]['population_tail'])
        for mode in ('pending', 'immediate'):
            k = arm, mode
            print(*k, dict(counts[k]), 'largest OUT stage by query', dict(winners[k]))
            print('windows with ordinary and tail', len(excess[k]), 'window median excess (us)',
                  dict(zip(STAGES, (round(median(v), 3) for v in zip(*excess[k])))))


if __name__ == '__main__':
    with ZipFile(Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).with_name('run.zip')) as capture:
        summarize(capture)
