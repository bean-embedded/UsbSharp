"""Replay receipt versus Task from raw data, without device access."""
from math import ceil
from statistics import mean, median
from board import require
from report import verify, metrics
from fixed_report import account, load
import receipt_study
import receipt_profile
import receipt_followup

EXPECTED = {
    'UsbSharp.dll': '4d9fb1eb39adf90a4e8152b7a5818fae350e865d2c8cfea34ade195870a5be39',
    'LinuxPerf.dll': 'e6386c0ce041b0ac23a63c1042d41053aebe3c069d0d00370ef9a2d00d465434',
    'LinuxPerf.deps.json': '6611f4f672c94f7b9f1341acf51daeb44b46b7253f212fafdf5b620a1f2c97fd',
    'CConfig': 'ad64e906626add7b5b4139393bb6cd7fc59ba1f958e468d679684a0e6071fb81',
    'RConfig': '0179a862b473a8b138c7563359cc4643b0fed73f0b0ceab9a3e94d3ce545861a',
}
FOLLOWUP = {**EXPECTED,
            'UsbSharp.dll':'5ed154a4cfaae728b6213c78393463ca247ffa7341513608c3cc44316d7e5aff',
            'LinuxPerf.dll':'00f404f1ee8e06f30bf792bd0929a1674d076ea148c26b78e12244bc880c002c',
            'eager': EXPECTED['UsbSharp.dll']}
PROFILE = {**EXPECTED, 'UsbSharp.dll':FOLLOWUP['UsbSharp.dll'],
           'LinuxPerf.dll':'4914f41d92a19b2a038d385d60959b5401d7d2b96b786ec9d801000ecb3163d9'}
FINAL_DRAIN = {**FOLLOWUP,'LinuxPerf.dll':'168e6d13e967622e58aaaa27820e4f7d797abc7edd0eca66066e45c52ccc845f'}
DRAIN = {**EXPECTED,'LinuxPerf.dll':'adb0c7eeba028bf9302f29305a9e547d3d7a56ab724ec06a9399500a98386448'}


def checked(data, plan):
    profile = plan is receipt_profile
    expected = {receipt_profile:PROFILE, receipt_study:EXPECTED, receipt_followup:FOLLOWUP}[plan]
    groups, _ = verify(data, plan, expected)
    for group in groups.values():
        for label,row in group.items():
            require(row['warm']['tid'] == row['hot']['tid'] > 0, 'changed fixed thread')
            if plan is not receipt_study:
                for key in ('first','drain'):
                    require(row[key]['consumedNs'] >= row[key]['drainNs'], 'consumption before terminal')
            for key in ('warm','hot'):
                w = row[key]
                require(w['mode']==('R' if label=='E' else label) and ('profile' in w)==profile, 'mismatched variant')
                if profile:
                    callers = [t for t in w['profile']['rows'] if t['caller']]
                    require(len(callers)==1 and callers[0]['tid']==w['tid'] and
                            callers[0]['name']=='LinuxPerf fixed', 'wrong TID')
    return groups


def display(data, plan):
    groups = checked(data, plan)
    labels = 'CER' if plan is receipt_followup else 'CR'
    for mode, counts in plan.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(plan.ORDER))]
        total = sum(sum(r['hot'][k] for k in ('rx','tx','status')) for g in trials for r in g.values())
        print(mode, 'hot USB', total, 'verified incl warmup', sum(counts)*len(labels)*len(trials))
        if plan is receipt_profile:
            print('mean CPU us/USB: owner, caller, JIT, other workers, other, gap, total, owner/caller switches per 10k')
            for label in 'CR':
                series = [account(g[label]) for g in trials]
                print(label, *[round(mean(c),4) for c in zip(*series)])
            continue
        def sample(row):
            m = metrics(row)
            return m + [row['drain']['consumedNs']/1e3] if plan is receipt_followup else m
        values = {k:[sample(g[k]) for g in trials] for k in labels}
        print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle %, B/USB [, consumed us]')
        for label, series in values.items():
            print(label, *[round(median(c),6) for c in zip(*series)])
            print('allocated bytes per window', [g[label]['hot']['alloc'] for g in trials])
        for a,b in (['RC','RE','EC'] if plan is receipt_followup else ['RC']):
            indices = [0,1,2,3,7] + ([8] if plan is receipt_followup else [])
            delta = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in indices]
                     for x,y in zip(values[a],values[b])]
            for title,col in zip(['CPU','throughput %','P99','drain','B/USB','consumed'],zip(*delta)):
                print(a+'-'+b,title,'median/min/max/lower',round(median(col),5),round(min(col),5),
                      round(max(col),5),sum(v<0 for v in col))


def drains(rows, final=False):
    plan = receipt_followup if final else receipt_study
    key = 'label' if final else 'mode'
    require([(r['group'],r['depth'],r[key]) for r in rows] ==
            [(i,d,k) for i,o in enumerate(plan.ORDER,1) for d in (1,4) for k in o], 'drain order')
    for r in rows:
        require(r['hashes']==(FINAL_DRAIN if final else DRAIN) and r['warmup']==16 and r['tid']>0 and
                len(r['ns'])==128 and min(r['ns'])>0, 'drain data')
        if final:
            require(r['mode']==('C' if r[key]=='C' else 'R') and len(r['consumed'])==128 and
                    all(c>=n for c,n in zip(r['consumed'],r['ns'])), 'consumption data')
    for d in [1,4]:
        for k in plan.ORDER[0]:
            for field in (['ns','consumed'] if final else ['ns']):
                t = sorted(v/1000 for r in rows if r['depth']==d and r[key]==k for v in r[field])
                print('drain',field,d,k,len(t),'median, P99, max us',median(t),t[ceil(.99*len(t))-1],max(t))


if __name__ == '__main__':
    display(load('receipt.jsonl'),receipt_study)
    drains(load('receipt-cancel.jsonl'))
    display(load('receipt-followup.jsonl'),receipt_followup)
    drains(load('receipt-final-cancel.jsonl'),True)
    display(load('receipt-profile.jsonl'),receipt_profile)
