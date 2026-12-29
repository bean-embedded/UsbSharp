"""Offline verification. All three modes use the same library and caller per study."""
from math import ceil
from statistics import mean, median

from board import require
from report import verify, metrics
from direct_report import breakdown
from queue_report import load
import fixed_study
import fixed_profile

EXPECTED = {
    'UsbSharp.dll': 'ae82b49c9b96c3bbd9701a8eb5c3d5596fe9e7fc5562a7e4cfbd50a45d97a99f',
    'LinuxPerf.dll': '656005d067ab944669155936a4ed9cb655b9cfc343f77ac14c97e76c8660e5d0',
    'LinuxPerf.deps.json': '6611f4f672c94f7b9f1341acf51daeb44b46b7253f212fafdf5b620a1f2c97fd',
    'AConfig': 'd6dc66a1eebab65b1ab26bc2bfc9b70fe27444f706eedf6c80497c6a394ed6bb',
    'BConfig': 'fb73db8d7abe7c345953ffafeb94285694d2e4a242a5a203747e7140970828f8',
    'CConfig': 'ad64e906626add7b5b4139393bb6cd7fc59ba1f958e468d679684a0e6071fb81',
}
PROFILE = {**EXPECTED, 'LinuxPerf.dll': '42e79337fe6997510d1a28c84ba30bad78284ebf103022acfc93889271c8a3e8'}
DRAIN = {**EXPECTED, 'LinuxPerf.dll': '46ae3d4a195fbde3b3beaf014591425c15418c25e38e74baed4f2e7128e92914'}


def checked(data, profile=False):
    plan = fixed_profile if profile else fixed_study
    groups, _ = verify(data, plan, PROFILE if profile else EXPECTED)
    for group in groups.values():
        for label,row in group.items():
            require(row['warm']['tid'] == row['hot']['tid'], 'changed caller')
            for window in ('warm','hot'):
                w = row[window]
                require(w['mode']==label and (w['tid']>0)==(label!='A'), 'wrong consumer')
                require(('profile' in w)==profile, 'wrong build')
                if profile:
                    callers = [t for t in w['profile']['rows'] if t['caller']]
                    require(callers and all(t['name']!='UsbSharp usbfs' for t in callers), 'invalid consumer')
                    if label!='A':
                        require(len(callers)==1 and callers[0]['tid']==w['tid'] and
                                callers[0]['name']=='LinuxPerf fixed', 'consumer migrated')
    return groups


def account(row):
    h = row['hot']
    p = h['profile']
    if not p['exited']:
        return breakdown(h)
    # Keep the full process clock. In a two-snapshot study a retired compiler
    # has no final reading, so explicitly retain the unassigned difference.
    previous = {t['tid']:t['name'] for t in row['warm']['profile']['rows']}
    require(all(previous.get(tid) == '.NET Tiered JIT' for tid in p['exited']),
            'unidentified exited thread')
    require(not any(t['tid'] in p['exited'] for t in p['rows']), 'invalid exit')
    measured = sum(t['ns'] for t in p['rows'])
    missing = h['cpuNs'] - measured
    require(0 <= missing < h['cpuNs']*.20, 'invalid residual')
    result = breakdown({**h, 'cpuNs':measured, 'profile':{**p, 'exited':[]}})
    result[5] = missing / sum(h[k] for k in ('rx','tx','status')) / 1000
    result[6] += result[5]
    print('exited JIT TIDs', p['exited'], 'unassigned us/op', round(result[5],4))
    return result


def display(groups, plan, profile):
    for mode, counts in plan.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(plan.ORDER))]
        total = sum(sum(r['hot'][k] for k in ('rx','tx','status')) for g in trials for r in g.values())
        print(mode, 'hot USB', total, 'including warmup', sum(counts)*3*len(trials))
        if profile:
            print('mean CPU us/USB: owner, caller, JIT, other workers, other, gap, total, owner/caller switches per 10k')
            for label in 'ABC':
                series = [account(g[label]) for g in trials]
                print(label, *[round(mean(c),4) for c in zip(*series)],
                      'max residual %', round(max(abs(r[5]/r[6]) for r in series)*100,3))
            continue
        values = {k:[metrics(g[k]) for g in trials] for k in 'ABC'}
        print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle %, B/USB')
        for label, series in values.items():
            print(label, *[round(median(c),5) for c in zip(*series)])
        for a,b in ['BA','CA','CB']:
            delta = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in (0,1,2,3,7)]
                     for x,y in zip(values[a],values[b])]
            print(a+'-'+b, 'CPU, rate %, P99, drain, B/USB (negative groups)',
                  *[f'{median(col):+.4f} ({sum(v<0 for v in col)})' for col in zip(*delta)])
            print('CPU changes', *[round(d[0],3) for d in delta])
            print('median paired efficiency ratio', round(median(y[0]/x[0] for x,y in zip(values[a],values[b])),4))


def extra(trace,cancel):
    require(''.join(t['label'] for t in trace)=='ABCCBA', 'bad trace order')
    for t in trace:
        require(t['hashes']==EXPECTED and t['binary']==EXPECTED['UsbSharp.dll'] and t['submit']==4099
                and t['discard']==3 and t['reap']>=4099, 'trace totals')
    for label in 'ABC':
        print('trace',label,*[sum(r[k] for r in trace if r['label']==label)
                              for k in ('wake','read','poll','reap','futex')])
    require([(r['group'],r['depth'],r['mode']) for r in cancel] ==
            [(i,d,k) for i,o in enumerate(fixed_study.ORDER,1) for d in (1,4) for k in o], 'drain order')
    for r in cancel:
        require(r['hashes']==DRAIN and r['warmup']==16 and (r['mode']!='A')==(r['tid']>0) and
                len(r['ns'])==128 and min(r['ns'])>0, 'drain data')
    for d in [1,4]:
        for k in 'ABC':
            t = sorted(ns/1000 for r in cancel if r['depth']==d and r['mode']==k for ns in r['ns'])
            print('drain',d,k,len(t),'median, P99, max us',median(t),t[ceil(.99*len(t))-1],max(t))


if __name__ == '__main__':
    display(checked(load('fixed.jsonl')), fixed_study, False)
    display(checked(load('fixed-profile.jsonl'), True), fixed_profile, True)
    extra(load('fixed-trace.jsonl'), load('fixed-cancel.jsonl'))
