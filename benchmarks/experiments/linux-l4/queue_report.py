"""Validate the complete four-way archive, including separate diagnostics."""
from collections import Counter
import json
from math import ceil
from pathlib import Path
from statistics import median

from board import require
from queue_study import ORDER, COUNTS
import queue_study
from report import metrics, verify

ROOT = Path(__file__).resolve().parent
DRAIN = 'b6f8fac996b931ccaac72b0ddf8d3ff4de3edba3ab718d2c8e8d58691069c27c'
EXPECTED = {
    'LinuxPerf.dll': '194fad9a81bd449fb013d1542d957c9bd1d9dee7a0293d506eab1c377c3659f8',
    'LinuxPerf.runtimeconfig.json': 'f2417ccb51764b64ca67985978b91e681054238cdf7b402706ad1af582de6647',
    'LinuxPerf.deps.json': '588b0988b1923e25a1194a72d6fee3bd10e5681d875f34772f8e5aa8cad557e2',
    'A': 'ac71bde3dac8954303e1b8dd1808b1a24adde97d2727652812612fa8632683e1',
    'B': '0589c2d1a877212069f98d1858696abf5966e84cbdf4361a99c1e689b72dd4fc',
    'C': '0089902994722eed024727528b04d27e2a9ecbc12ca05d810af9f3419d78a5b8',
    'D': '6317e42c58b143d26622bb0fe1d48795fe2ea99257820679aee8b11165f5aa19',
}


def load(file):
    return list(map(json.loads, (ROOT/file).read_text(encoding='utf8').splitlines()))


def hot(lines):
    groups, _ = verify(lines, queue_study, EXPECTED)
    require(all(Counter(column) == Counter('ABCD'*2) for column in zip(*ORDER)), 'position imbalance')
    for mode, counts in COUNTS.items():
        trials = [groups[mode, i+1] for i in range(len(ORDER))]
        transfers = sum(r['hot'][k] for g in trials for r in g.values() for k in ['rx','tx','status'])
        print(mode, 'hot USB', transfers, 'verified incl warmup', sum(counts)*len(trials)*4)
        values = {k: [metrics(g[k]) for g in trials] for k in 'ABCD'}
        print('CPU us/op, units/sec, P99 us, drain us, MiB/sec, threads, idle %, B/op')
        for k, v in values.items():
            print(k, *[round(median(a), 5) for a in zip(*v)])
        print('candidate - reference, throughput in %, parentheses = number of positive differences')
        for key in ['BA','CA','DA','DC','DB']:
            a, b = key
            delta = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in (0,1,2,3,7)]
                     for x,y in zip(values[a],values[b])]
            print(key, *[f'{median(col):+.4f} ({sum(v>0 for v in col)})' for col in zip(*delta)])
            print('  CPU range', round(min(d[0] for d in delta), 4), round(max(d[0] for d in delta), 4),
                  'allocation range', round(min(d[4] for d in delta), 4), round(max(d[4] for d in delta), 4))
    return groups


def diagnostics(trace, cancel):
    require(''.join(r['label'] for r in trace) == 'ABCDDCBA', 'trace order')
    for r in trace:
        require(r['binary'] == EXPECTED[r['label']] and r['submit'] == 4099 and r['discard'] == 3
                and r['reap'] >= r['submit'] and 0 < r['read'] <= r['wake'], 'invalid trace')
    for label in 'ABCD':
        print('trace', label, *[sum(r[k] for r in trace if r['label'] == label)
                              for k in ('wake','read','poll','reap','futex')])
    require([(r['group'],r['depth'],r['label']) for r in cancel] ==
            [(i,d,k) for i,o in enumerate(ORDER[:4],1) for d in (1,4) for k in o], 'drain order')
    for r in cancel:
        require(r['library'] == EXPECTED[r['label']] and r['caller'] == DRAIN and r['warmup'] == 16
                and len(r['ns']) == 128 and min(r['ns'])>0, 'invalid cancellation')
    for d in [1,4]:
        for k in 'ABCD':
            t = sorted(ns/1000 for r in cancel if r['depth'] == d and r['label'] == k for ns in r['ns'])
            print('drain', d, k, len(t), 'median, P99, max us', median(t), t[ceil(.99*len(t))-1], max(t))


if __name__ == '__main__':
    hot(load('queue.jsonl'))
    diagnostics(load('queue-trace.jsonl'), load('queue-cancel.jsonl'))
