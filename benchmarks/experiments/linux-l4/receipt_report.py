"""Replay receipt versus Task from raw data, without device access."""
from math import ceil
from statistics import mean, median
from board import require
from report import verify, metrics
from fixed_report import account, load
import receipt_study
import receipt_profile

EXPECTED = {
    'UsbSharp.dll': '4d9fb1eb39adf90a4e8152b7a5818fae350e865d2c8cfea34ade195870a5be39',
    'LinuxPerf.dll': 'e6386c0ce041b0ac23a63c1042d41053aebe3c069d0d00370ef9a2d00d465434',
    'LinuxPerf.deps.json': '6611f4f672c94f7b9f1341acf51daeb44b46b7253f212fafdf5b620a1f2c97fd',
    'CConfig': 'ad64e906626add7b5b4139393bb6cd7fc59ba1f958e468d679684a0e6071fb81',
    'RConfig': '0179a862b473a8b138c7563359cc4643b0fed73f0b0ceab9a3e94d3ce545861a',
}
PROFILE = {**EXPECTED,'LinuxPerf.dll':'3f598a3b894a43c39b90493c97c26a8589d97e6f63d1bb69bc71304931ad51ce'}
DRAIN = {**EXPECTED,'LinuxPerf.dll':'adb0c7eeba028bf9302f29305a9e547d3d7a56ab724ec06a9399500a98386448'}


def checked(data, profile=False):
    plan = receipt_profile if profile else receipt_study
    groups, _ = verify(data, plan, PROFILE if profile else EXPECTED)
    for group in groups.values():
        for label,row in group.items():
            require(row['warm']['tid'] == row['hot']['tid'] > 0, 'changed fixed thread')
            for key in ('warm','hot'):
                w = row[key]
                require(w['mode']==label and ('profile' in w)==profile, 'mismatched variant')
                if profile:
                    callers = [t for t in w['profile']['rows'] if t['caller']]
                    require(len(callers)==1 and callers[0]['tid']==w['tid'] and
                            callers[0]['name']=='LinuxPerf fixed', 'wrong TID')
    return groups


def display(data, profile=False):
    groups = checked(data, profile)
    plan = receipt_profile if profile else receipt_study
    for mode, counts in plan.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(plan.ORDER))]
        total = sum(sum(r['hot'][k] for k in ('rx','tx','status')) for g in trials for r in g.values())
        print(mode, 'hot USB', total, 'verified incl warmup', sum(counts)*2*len(trials))
        if profile:
            print('mean CPU us/USB: owner, caller, JIT, other workers, other, gap, total, owner/caller switches per 10k')
            for label in 'CR':
                series = [account(g[label]) for g in trials]
                print(label, *[round(mean(c),4) for c in zip(*series)])
            continue
        values = {k:[metrics(g[k]) for g in trials] for k in 'CR'}
        print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle %, B/USB')
        for label, series in values.items():
            print(label, *[round(median(c),6) for c in zip(*series)])
            print('allocated bytes per window', [g[label]['hot']['alloc'] for g in trials])
        delta = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in (0,1,2,3,7)]
                 for x,y in zip(values['R'],values['C'])]
        for title,col in zip(['CPU','throughput %','P99','drain','B/USB'],zip(*delta)):
            print('R-C',title,'median/min/max/lower',round(median(col),5),round(min(col),5),
                  round(max(col),5),sum(v<0 for v in col))


def drains(rows):
    require([(r['group'],r['depth'],r['mode']) for r in rows] ==
            [(i,d,k) for i,o in enumerate(receipt_study.ORDER,1) for d in (1,4) for k in o], 'drain order')
    for r in rows:
        require(r['hashes']==DRAIN and r['warmup']==16 and r['tid']>0 and
                len(r['ns'])==128 and min(r['ns'])>0, 'drain data')
    for d in [1,4]:
        for k in 'CR':
            series = [sorted(v/1000 for v in r['ns']) for r in rows if r['depth']==d and r['mode']==k]
            t = sorted(ns for seq in series for ns in seq)
            print('drain',d,k,len(t),'median, P99, max us', median(t),t[ceil(.99*len(t))-1],max(t))
            print('per process P99', [round(seq[ceil(.99*len(seq))-1],2) for seq in series])


if __name__ == '__main__':
    display(load('receipt.jsonl'))
    display(load('receipt-profile.jsonl'), True)
    drains(load('receipt-cancel.jsonl'))
