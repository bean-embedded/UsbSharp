"""Offline verification of the two recorded experiments. No device access."""
import json
from pathlib import Path
from statistics import median
import paired
import run
from board import require

ROOT = Path(__file__).resolve().parent
LIB = '3cc7de43a39df13b995042e69c922c4046d3b41edccba812dc7902f15b8a7e1f'


def metrics(row):
    h, d = row['hot'], row['drain']
    transfers = h['rx'] + h['tx'] + h['status']
    sec = h['wallNs'] / 1e9
    return [h['cpuNs'] / transfers / 1e3, h['count'] / sec, h['p99Ns'] / 1e3,
            d['drainNs'] / 1e3, h['bytes'] / sec / 1048576,
            h['threads'], d['idleNs'] * 100 / d['idleWallNs'],
            None if h['alloc'] is None else h['alloc'] / transfers]


def verify(lines, plan, expected=None, native=None):
    if native is None:
        native = 'AB' if plan is run else ''
    groups, binaries = {}, None
    for g in lines:
        key = (g['mode'], g['group'])
        require(key not in groups and not g.get('pilot'), 'duplicate group or pilot')
        require(1 <= key[1] <= len(plan.ORDER) and plan.ORDER[key[1]-1] == g['order'] ==
                ''.join(r['backend'] for r in g['results']), 'order')
        if binaries is None:
            binaries = g['hashes']
        require(g['hashes'] == binaries, 'binaries changed')
        if expected is not None:
            require(binaries == expected, 'unexpected binaries')
        elif plan is run:
            require(binaries['UsbSharp.dll'] == LIB, 'baseline asset')
        else:
            require(binaries['X'] != binaries['Y'], 'same paired library')
        counts = plan.COUNTS[g['mode']]
        for row in g['results']:
            require(row['mode'] == key[0], 'mode')
            for w in ('warm', 'hot'):
                require((row[w]['alloc'] is None) == (row['backend'] in native), 'allocation units')
            run.check(row, counts)
            for w in ('warm', 'hot'):
                m = row[w]
                if m['alloc'] is not None:
                    require(m['alloc'] > 0, 'missing managed allocations')
            require(row['drain']['idleNs'] > 0, 'idle CPU')
        if key[0] == 'can':
            n = sum(counts)*len(g['results'])
            require(g['restored'] and g['initial']['enabled'] == g['final']['enabled'] == [0, 0]
                    and g['original'] == ['0a02001d000a0002000200050002000200e803000000']*2
                    and g['test'] == '0b02001d000a00020001000c0003000300e803000000'
                    and g['watchdog'] == '00e8030000', 'restore')
            require(run.deltas(g['initial'], g['final'], 'tx') == [n,n,0,0,0,0] and
                    run.deltas(g['initial'], g['final'], 'rx') == [0,0,0,0,n,0], 'block counters')
        groups[key] = {r['backend']: r for r in g['results']}
    require(set(groups) == {(m,i) for m in plan.COUNTS for i in range(1,len(plan.ORDER)+1)}, 'missing groups')
    return groups, binaries


def describe(groups, plan):
    print('CPU us/USB, units/s, P99 us, drain us, MiB/s, threads, idle % of core, B/USB')
    for mode in plan.COUNTS:
        sets = [groups[(mode,i)] for i in range(1,7)]
        total = sum(sum(r['hot'][k] for k in ('rx','tx','status')) for g in sets for r in g.values())
        print(mode, 'verified incl. warmup', sum(plan.COUNTS[mode])*len(sets)*len(sets[0]), 'hot USB', total)
        values = {key:[metrics(g[key]) for g in sets] for key in sets[0]}
        for label, series in values.items():
            print(label, *['-' if col[0] is None else round(median(col),5) for col in zip(*series)])
        for a,b in ([('C','A'),('C','B')] if plan is run else [('Y','X')]):
            diffs = []
            for x,y in zip(values[a], values[b]):
                delta = [(p-q) if q is not None else None for p,q in zip(x,y)]
                delta[1] = (x[1]/y[1]-1)*100
                diffs.append(delta)
            print(a + '-' + b, 'throughput in %')
            for idx, title in [(0,'CPU'),(1,'rate'),(2,'P99'),(3,'drain'),(7,'alloc')]:
                d = [v[idx] for v in diffs]
                if d[0] is not None:
                    print(title, 'median, range, lower', round(median(d),5), round(min(d),5), round(max(d),5),
                          sum(x < 0 for x in d))


if __name__ == '__main__':
    previous = None
    for file, plan in [('baseline.jsonl',run),('endpoint.jsonl',paired)]:
        data = (ROOT/file).read_text(encoding='utf8').splitlines()
        groups, hashes = verify(list(map(json.loads,data)), plan)
        if previous:
            require(hashes['X'] == 'f66108e047df4af11118eb3beeb99d05d371f266eed00857c8560928a95a6027' and
                    hashes['Y'] == '31f988ae6863699259a8e39864e64a0ce7210f09d20516518e377e4284a7a699',
                    'unexpected archived comparison binaries')
            for name in ['LinuxPerf.dll', 'LinuxPerf.runtimeconfig.json']:
                require(hashes[name] == previous[name], 'managed caller changed')
        previous = hashes
        print(file)
        describe(groups, plan)
        if plan is run:
            trace_hash = {'A': hashes['usbfs'], 'B': hashes['libusb']}
        else:
            trace_hash['Y'] = hashes['Y']
    diagnostics = list(map(json.loads, (ROOT/'trace.jsonl').read_text().splitlines()))
    require([r['backend'] for r in diagnostics] == ['A', 'B', 'Y'], 'missing traces')
    for r in diagnostics:
        require(r['binary'] == trace_hash[r['backend']] and r['queries'] == 2048 and
                r['discard'] == r['silentReads'] == 3 and r['reap'] >= r['submit'] == 4099,
                'trace mismatch')
