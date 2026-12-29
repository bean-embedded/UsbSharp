"""Offline A/Q/D comparison, including independently collected thread CPU clocks."""
from math import ceil
from statistics import mean, median
import direct_profile
import direct_long
import direct_study
from board import require
from queue_report import DRAIN, load
from report import verify, metrics

DLL = '1012dabad70685631e79b3d3c84daebc640a46ad9e82c0c02d945875b5429b46'
CFG = 'f2417ccb51764b64ca67985978b91e681054238cdf7b402706ad1af582de6647'
EXPECTED = {
    'LinuxPerf.dll': '194fad9a81bd449fb013d1542d957c9bd1d9dee7a0293d506eab1c377c3659f8',
    'LinuxPerf.deps.json': '588b0988b1923e25a1194a72d6fee3bd10e5681d875f34772f8e5aa8cad557e2',
    'AConfig': CFG, 'QConfig': CFG,
    'DConfig': '8564a808463fa65f14f912368bb27d738d1bd2ca42a1050a64a13ad3dadb060d',
    'A': '6317e42c58b143d26622bb0fe1d48795fe2ea99257820679aee8b11165f5aa19',
    'Q': DLL, 'D': DLL,
}
PROFILE = {k: v for k,v in EXPECTED.items() if k not in ('A','AConfig')}
PROFILE['LinuxPerf.dll'] = '2bb6196086aeafae489d2cb5071f949e99a5c9e473c9ba4f95ae9966b4a365d6'


def windows(lines):
    groups, _ = verify(lines, direct_study, EXPECTED)
    for mode, counts in direct_study.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(direct_study.ORDER))]
        require(all('profile' not in r['hot'] for g in trials for r in g.values()), 'profile in main study')
        transfers = sum(r['hot'][k] for g in trials for r in g.values() for k in ('rx','tx','status'))
        print(mode, 'hot USB', transfers, 'verified incl warmup', sum(counts)*len(trials)*3)
        print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle %, B/USB')
        values = {k:[metrics(g[k]) for g in trials] for k in 'AQD'}
        for k,v in values.items():
            print(k, *[round(median(col),5) for col in zip(*v)])
        for a,b in ['DQ','QA','DA']:
            delta = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in (0,1,2,3,7)]
                     for x,y in zip(values[a],values[b])]
            print(a+'-'+b, 'CPU, rate %, P99, drain, B/USB (negative groups)',
                  *[f'{median(col):+.4f} ({sum(v<0 for v in col)})' for col in zip(*delta)])
            print('CPU changes', *[round(d[0],3) for d in delta])


def breakdown(h):
    n = sum(h[k] for k in ('rx','tx','status'))
    p = h['profile']
    rows = p['rows']
    require(not p['exited'] and len({r['tid'] for r in rows}) == len(rows), 'missing or repeated thread')
    require(all(min(r['ns'],r['voluntary'],r['preempted'])>=0 for r in rows), 'negative counter')
    owner = [r for r in rows if r['name'] == 'UsbSharp usbfs']
    caller = [r for r in rows if r['caller']]
    require(len(owner)==1 and not owner[0]['caller'] and caller, 'thread identity')
    workers = [r for r in rows if not r['caller'] and r['name'] == '.NET TP Worker']
    jit = [r for r in rows if r['name'] == '.NET Tiered JIT']
    others = [r for r in rows if r not in owner+caller+workers+jit]
    diff = h['cpuNs'] - sum(r['ns'] for r in rows)
    require(abs(diff) < h['cpuNs']*.02, 'thread clock mismatch exceeds 2%')
    cpu = [sum(r['ns'] for r in g) for g in [owner, caller, jit, workers, others]]
    switches = [sum(r['voluntary']+r['preempted'] for r in g)*10000/n for g in [owner, caller]]
    return [x/1000/n for x in cpu+[diff,h['cpuNs']]] + switches


def profiles(lines, plan=direct_profile):
    groups, _ = verify(lines, plan, PROFILE)
    for mode, counts in plan.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(plan.ORDER))]
        values = {k:[breakdown(g[k]['hot']) for g in trials] for k in 'QD'}
        values['D-Q'] = [[y-x for x,y in zip(q,d)] for q,d in zip(values['Q'],values['D'])]
        print(mode, 'independent diagnostic units', sum(counts)*len(trials)*2)
        print('mean CPU us/USB: owner, caller threads, tiered JIT, other workers, other, residual, total, owner/caller switches per 10k')
        for key, rows in values.items():
            print(key, *[round(mean(col),5) for col in zip(*rows)])
        print('D-Q owner/caller/process', [[round(row[i],3) for i in (0,1,6)] for row in values['D-Q']])
        print('relative thread vs process discrepancy, max %',
              max(abs(r[5]/r[6])*100 for k in 'QD' for r in values[k]))


def diagnostics(trace, cancel):
    require(''.join(r['label'] for r in trace)=='QDDQ', 'trace order')
    for r in trace:
        require(r['binary']==DLL and r['submit']==4099 and r['discard']==3 and
                r['reap']>=r['submit'] and 0<r['read']<=r['wake'], 'invalid trace')
    for label in 'QD':
        print('trace', label, *[sum(r[k] for r in trace if r['label']==label)
                               for k in ('wake','read','poll','reap','futex')])
    require([(r['group'],r['depth'],r['label']) for r in cancel] ==
            [(i,d,k) for i,o in enumerate(direct_profile.ORDER,1) for d in (1,4) for k in o], 'drain order')
    for r in cancel:
        require(r['library']==DLL and r['caller']==DRAIN and r['warmup']==16 and
                len(r['ns'])==128 and min(r['ns'])>0, 'invalid cancellation')
    for d in [1,4]:
        for k in 'QD':
            t = sorted(ns/1000 for r in cancel if r['depth']==d and r['label']==k for ns in r['ns'])
            print('drain', d, k, len(t), 'median, P99, max us', median(t), t[ceil(.99*len(t))-1], max(t))


if __name__ == '__main__':
    windows(load('direct.jsonl'))
    profiles(load('direct-profile.jsonl'))
    profiles(load('direct-long.jsonl'), direct_long)
    diagnostics(load('direct-trace.jsonl'), load('direct-cancel.jsonl'))
