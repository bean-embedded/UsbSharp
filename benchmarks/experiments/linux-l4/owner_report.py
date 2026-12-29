"""Replay the five-way owner study and verify the separate wait and thread diagnostics."""
from collections import Counter
from itertools import permutations
from math import ceil
from statistics import mean, median
from board import require
from report import metrics, verify
from queue_report import load
import owner_study
import owner_profile
import owner_diagnostics

MANAGED = {
    'UsbSharp.dll':'b3527937f27088d599e76cd7799d2d9580e1867d5e8afe7d5d77d6bafa8d9fdc',
    'LinuxPerf.dll':'d08b12d9f51eb36394355641c0685d1a83b9600f01cc59f46676fb969d536cb4',
    'LinuxPerf.deps.json':'6611f4f672c94f7b9f1341acf51daeb44b46b7253f212fafdf5b620a1f2c97fd',
    'CConfig':'ad64e906626add7b5b4139393bb6cd7fc59ba1f958e468d679684a0e6071fb81',
    'RConfig':'0179a862b473a8b138c7563359cc4643b0fed73f0b0ceab9a3e94d3ce545861a',
    'SConfig':'f4e421af353b02646914902de2b17060c65619386c521018574d95344784e1d6'
}
EXPECTED = {**MANAGED,
            'usbfs':'ae1130f08836ed8877999a61cbf6b74957da649970874c815c5cc3f8461930da',
            'libusb':'af6d5c055119b3157739805f933d106a6f49ce84b644a7446431a29d5d1e982e'}
PROFILE = {**MANAGED,'LinuxPerf.dll':'2b303642a745c9e84ff9f623b1771ebb2774ae58ad1940210bfede15d09ad19b'}
DRAIN = {**MANAGED,'LinuxPerf.dll':'e86272a82cf25afdfd0319e4dbe06a4b5be00650bccc5cb791caa2844ba42ec1'}


def checked(data, profile=False):
    plan = owner_profile if profile else owner_study
    if not profile:
        labels = owner_study.LABELS
        require(all(Counter(x)==Counter(labels*2) for x in zip(*plan.ORDER)), 'position imbalance')
        pairs = Counter((a,b) for order in plan.ORDER for a,b in zip(order,order[1:]))
        require(pairs==Counter({p:2 for p in permutations(labels,2)}), 'predecessor imbalance')
    groups,_ = verify(data,plan,PROFILE if profile else EXPECTED,native='AB')
    for group in groups.values():
        for label,row in group.items():
            if label in 'AB':
                continue
            require(row['warm']['tid']==row['hot']['tid']>0, 'changed owner')
            for key in ('first','drain'):
                require(row[key]['consumedNs'] >= row[key]['drainNs'], 'early consumption')
            for key in ('warm','hot'):
                w=row[key]
                require(w['mode']==label and ('profile' in w)==profile, 'wrong mode')
                if profile:
                    threads = w['profile']['rows']
                    callers = [t for t in threads if t['caller']]
                    owners = [t for t in threads if t['name']=='UsbSharp usbfs']
                    require(len(callers)==1 and callers[0]['tid']==w['tid'] and
                            callers[0]['name']=='LinuxPerf fixed', 'consumer migrated')
                    require(len(owners)==int(label=='R'), 'unexpected USB worker')
    return groups


def display(data):
    groups = checked(data)
    for mode, counts in owner_study.COUNTS.items():
        trials = [groups[mode,i+1] for i in range(len(owner_study.ORDER))]
        total = sum(sum(r['hot'][k] for k in ('rx','tx','status')) for g in trials for r in g.values())
        print(mode, 'hot USB',total,'verified incl warmup',sum(counts)*5*len(trials))
        values = {k:[metrics(g[k]) for g in trials] for k in 'ABCRS'}
        print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle %, B/USB')
        for label,series in values.items():
            print(label,*['-' if col[0] is None else round(median(col),6) for col in zip(*series)])
            if label in 'CRS':
                print('through consumption us',median(g[label]['drain']['consumedNs']/1e3 for g in trials))
        cpu=[v[0] for v in values['S']]
        print('S CPU',*[round(x,3) for x in cpu],'<=25',sum(x<=25 for x in cpu))
        for other in 'RCAB':
            diffs = [[x[i]-y[i] if i!=1 else 100*(x[i]/y[i]-1) for i in (0,1,2,3)]
                     for x,y in zip(values['S'],values[other])]
            print('S-'+other,'CPU, rate %, P99, drain (negative groups)',
                  *[f'{median(c):+.5f} ({sum(v<0 for v in c)})' for c in zip(*diffs)])
            print('CPU delta range',round(min(d[0] for d in diffs),4),round(max(d[0] for d in diffs),4),
                  'paired CPU %',round(median(100*(x[0]/y[0]-1) for x,y in zip(values['S'],values[other])),5),
                  'paired CPU efficiency ratio',round(median(y[0]/x[0] for x,y in zip(values['S'],values[other])),5))


def thread_counts(row):
    h = row['hot']
    n = sum(h[k] for k in ('rx','tx','status'))
    threads = h['profile']['rows']
    exited = h['profile']['exited']
    previous = {r['tid']:r['name'] for r in row['warm']['profile']['rows']}
    require(len({t['tid'] for t in threads})==len(threads) and
            all(min(t['ns'],t['voluntary'],t['preempted'])>=0 for t in threads), 'thread counters')
    require(all(previous.get(t)=='.NET Tiered JIT' for t in exited), 'unidentified exited thread')
    owner = [t for t in threads if t['name']=='UsbSharp usbfs']
    caller = [t for t in threads if t['caller']]
    jit = [t for t in threads if t['name']=='.NET Tiered JIT']
    others = [t for t in threads if t not in owner+caller+jit]
    diff = h['cpuNs']-sum(t['ns'] for t in threads)
    if exited:
        require(0 <= diff <= h['cpuNs']*.2 and not any(t['tid'] in exited for t in threads),
                'inconsistent residual after exit')
        print('unassigned after JIT exit',exited,round(diff/n/1e3,3),'us/USB')
    else:
        require(abs(diff)<h['cpuNs']*.02, 'thread clock mismatch')
    parts = [sum(t['ns'] for t in group) for group in (owner,caller,jit,others)]
    switches = [sum(t['voluntary']+t['preempted'] for t in group)*10000/n for group in (owner,caller)]
    return [x/n/1e3 for x in parts+[diff,h['cpuNs']]]+switches


def profiles(data):
    groups=checked(data,True)
    for mode,counts in owner_profile.COUNTS.items():
        trials=[groups[mode,i+1] for i in range(len(owner_profile.ORDER))]
        print(mode,'profile incl warmup',sum(counts)*2*len(trials))
        print('mean owner, caller, JIT, other, gap, total, owner/caller switches per 10k')
        for label in 'RS':
            series = [thread_counts(g[label]) for g in trials]
            print(label,*[round(mean(c),5) for c in zip(*series)])


def diagnostics(trace,drain):
    require(''.join(r['label'] for r in trace)=='RSSR', 'trace order')
    for r in trace:
        require(r['hashes']==MANAGED and r['binary']==MANAGED['UsbSharp.dll'] and
                r['submit']==4099 and r['discard']==3 and r['reap']>=4099, 'trace totals')
        ids = r['tids']
        require(ids['submit']==[r['consumer']] and len(ids['reap'])==1 and
                ids['reap']==ids['usbPoll']==ids['discard'] and
                (ids['submit']==ids['reap'])==(r['label']=='S'), 'wrong syscall owner')
    for label in 'RS':
        print('trace',label,*[sum(r[k] for r in trace if r['label']==label)
                              for k in ('wake','read','poll','reap','futex')])
    require([(r['group'],r['depth'],r['mode']) for r in drain] ==
            [(i,d,k) for i,o in enumerate(owner_diagnostics.ORDER,1) for d in (1,4) for k in o], 'drain order')
    for r in drain:
        require(r['hashes']==DRAIN and r['warmup']==16 and r['tid']>0 and
                len(r['ns'])==len(r['consumed'])==128 and min(r['ns'])>0 and
                all(c>=n for c,n in zip(r['consumed'],r['ns'])), 'drain times')
    for depth in [1,4]:
        for label in 'CRS':
            for field in ['ns','consumed']:
                t = sorted(v/1000 for r in drain if r['depth']==depth and r['mode']==label for v in r[field])
                print('drain',field,depth,label,len(t),'median/P99/max us',median(t),t[ceil(.99*len(t))-1],max(t))


if __name__ == '__main__':
    display(load('owner.jsonl'))
    profiles(load('owner-profile.jsonl'))
    diagnostics(load('owner-trace.jsonl'),load('owner-cancel.jsonl'))
