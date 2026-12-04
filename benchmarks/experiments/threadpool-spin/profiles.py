"""Archive and replay the two hot WPR pairs. CPU is zero minus default here."""
import argparse
from collections import Counter
import gzip
import io
import json
from pathlib import Path
from statistics import median
from zipfile import ZipFile, ZIP_DEFLATED
from study import HERE, PROFILE, cpu, digest, load, validate_capture


def category(sample):
    # Use a positive semaphore/wake frame. A generic worker caller alone cannot identify a wake.
    stack = sample['Stack']
    if sample['Group'] == 'worker-spin':
        return 'spin'
    if any(marker in stack for marker in ('LowLevelLifoSemaphore.MaybeWake', 'LowLevelLifoSemaphore.Unblock',
            'LowLevelLifoSemaphore.Release(')) or ('WorkerThread.MaybeAddWorkingWorker' in stack and
            any(marker in stack for marker in ('WakeByAddress', 'AlertThreadByThreadId', 'Unblock'))):
        return 'wake'
    if 'LowLevelLifoSemaphore.' in stack and any(marker in stack for marker in
            ('LowLevelLifoSemaphore.Block(', 'WaitOnAddress', 'NtWaitForAlertByThreadId')):
        return 'block'
    if sample['Group'] == 'worker-semaphore':
        return 'other semaphore'
    if sample['Group'] in ('worker-dispatch', 'publish-schedule'):
        return 'dispatch and publish'
    return 'other sampled'


def pack(path, ledger, directory):
    header, rows = load(ledger)
    if not header['wpr'] or header['profile'] != digest(PROFILE):
        raise ValueError('Expected spin scheduler profile')
    with ZipFile(path, 'x', ZIP_DEFLATED) as archive:
        archive.write(ledger, 'diagnostic.jsonl')
        for row in rows:
            if not row['hot']: continue
            etl = directory / row['etl']
            prefix = etl.stem
            report = json.loads(etl.with_suffix('.json').read_bytes())
            report.pop('Groups')  # All underlying counts and signatures are in the adjacent gzip.
            report['etlSha256'] = digest(etl)
            archive.writestr(prefix+'.json', json.dumps(report))
            archive.write(etl.with_suffix('.json.gz'), prefix+'.json.gz')


def analyze(path, main_path):
    with ZipFile(path) as archive:
        header, *rows = map(json.loads, archive.read('diagnostic.jsonl').splitlines())
        validate_capture(header, rows)
        main, main_rows = load(main_path)
        if (not header['wpr'] or header['sha256'] != main['sha256'] or header['configs'] != main['configs']
            or rows[0]['runtime'] != main_rows[0]['runtime']):
            raise ValueError('WPR build or runtime configs differ from main')
        pairs = {}
        coverage = []
        for row in rows:
            if not row['hot']: continue
            prefix = Path(row['etl']).stem
            report = json.loads(archive.read(prefix+'.json'))
            n = row['result']['WindowTransfers']
            if (row['result']['Workload'] != main_rows[0]['result']['Workload'] or
                (report['Block'], report['Mode'], report['pid'], report['Transfers'], report['EventsLost']) !=
                (row['block'], row['mode'], row['pid'], n, 0)):
                raise ValueError(f'Mismatched profile {prefix}')
            counts = Counter()
            for sample in json.load(gzip.GzipFile(fileobj=io.BytesIO(archive.read(prefix+'.json.gz')))):
                counts[category(sample)] += sample['Samples']
            if sum(counts.values()) != report['Samples'] or report['Samples'] != sum(report['Threads'].values()):
                raise ValueError(f'Missing samples {prefix}')
            us = Counter({k: v*report['IntervalUs']/n for k,v in counts.items()})
            us['sampled CPU'] = sum(us.values())
            us['process CPU'] = cpu(row['result'])
            us['residual'] = us['process CPU'] - us['sampled CPU']
            for k,v in report['Scheduler'].items():
                us[k+' / 10k'] = 10000*v/n
            pairs[row['block'],row['mode']] = us
            coverage.append((n,report['Samples'],report['WithStack']))
        print('Diagnostic transfers / samples / with stacks:', *(sum(c[i] for c in coverage) for i in range(3)))
        for key in ('spin','block','wake','dispatch and publish','other semaphore','other sampled','sampled CPU','process CPU','residual',
                    'Blocked / 10k','Readied / 10k','SwitchedIn / 10k'):
            a = [pairs[i,'default'][key] for i in (1,2)]
            b = [pairs[i,'zero'][key] for i in (1,2)]
            delta = [v-u for u,v in zip(a,b)]
            print(f'{key:22} {median(a):9.3f} {median(b):9.3f} {median(delta):+9.3f}  '+ ' '.join(f'{x:+.2f}' for x in delta))


if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('archive',type=Path,nargs='?',default=HERE/'profiles.zip')
    p.add_argument('--pack',nargs=2,type=Path,metavar=('DIAGNOSTIC_JSONL','TRACE_DIR'))
    p.add_argument('--main', type=Path, default=HERE/'runs.jsonl')
    args = p.parse_args()
    if args.pack: pack(args.archive, *args.pack)
    analyze(args.archive, args.main)
