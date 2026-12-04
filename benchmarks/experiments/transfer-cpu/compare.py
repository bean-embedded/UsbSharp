"""Recompute each exclusive stack bucket directly from the archived hot samples."""
from collections import Counter
from io import BytesIO
import gzip
import json
from math import isclose
from pathlib import Path
from statistics import median
import sys
from zipfile import ZipFile
from study import HERE, ORDERS, MODES, check, cpu, load


def summarize(archive, main):
    header, rows = load(main)
    if header['wpr']: raise ValueError('Expected uninstrumented main ledger')
    values = {}
    with ZipFile(archive) as z:
        info = json.loads(z.read('manifest.json'))
        if info['sha256'] != header['sha256']: raise ValueError('Diagnostic build differs')
        for block, order in enumerate(ORDERS[:4], 1):
            for code in order:
                mode = MODES[code]
                prefix = f'{block}-{mode}'
                data = json.loads(z.read(prefix+'.json'))
                row, summary = data['window'], data['profile']
                check(row)
                if (not row['hot'] or row['dll'] != header['sha256']['UsbSharp.dll'] or row['result']['Workload'] != rows[0]['result']['Workload']
                    or (row['block'], row['mode'], row['pid'], row['result']['WindowTransfers']) != (block, mode, summary['pid'], summary['Transfers'])
                    or (summary['Block'], summary['Mode'], summary['EventsLost']) != (block, mode, 0)):
                    raise ValueError(f'Mismatched hot window: {prefix}')
                counts = Counter()
                for path in json.load(gzip.GzipFile(fileobj=BytesIO(z.read(prefix+'.json.gz')))):
                    counts[path['Group']] += path['Samples']
                if sum(counts.values()) != summary['Samples'] or sum(summary['Threads'].values()) != summary['Samples']:
                    raise ValueError(f'Incomplete stack or thread counts: {prefix}')
                rate = summary['IntervalUs'] / summary['Transfers']
                terms = Counter({g: n * rate for g, n in counts.items()})
                sampled = sum(terms.values())
                if not isclose(sampled, summary['SampledUs']) or not isclose(cpu(row['result']), summary['ProcessUs']):
                    raise ValueError(f'CPU totals differ: {prefix}')
                terms.update({'sampling residual': cpu(row['result'])-sampled, 'sampled CPU': sampled, 'process CPU': cpu(row['result'])})
                values[block, mode] = terms
    keys = set.union(*(set(v) for v in values.values()))
    table = []
    for key in keys:
        pool = [values[i, 'pool'][key] for i in range(1,5)]
        session = [values[i, 'session'][key] for i in range(1,5)]
        deltas = [a-b for a, b in zip(pool, session)]
        table.append((median(deltas), key, median(pool), median(session), deltas))
    print('group | pool | session | paired median | paired differences (us/transfer)')
    for delta, group, pool, session, diffs in sorted(table, reverse=True):
        print(f'{group:20} {pool:8.3f} {session:8.3f} {delta:+8.3f}  ' + ' '.join(f'{d:+.2f}' for d in diffs))


if __name__ == '__main__':
    summarize(Path(sys.argv[1]) if len(sys.argv)>1 else HERE/'hot-stacks.zip', HERE/'runs.jsonl')
