"""Replay exclusive leaf-first CPU attribution from (native TID, stack) counts."""
import argparse
from collections import Counter
import gzip
import io
import json
from math import isclose
from pathlib import Path
from statistics import mean, median
from zipfile import ZipFile, ZIP_DEFLATED

from capture import KEY, ORDERS, PROFILE, RECEIPT, digest
from compare import check, cpu


def consumer(stack):
    return any('CanLoopbackStream+<MeasureAsync>' in frame and '.MoveNext(' in frame
               for frame in stack.split(' <- '))


def bucket(path, owner, direct):
    stack = path['Stack']
    is_owner = path['Tid'] == owner
    in_loop = consumer(stack)
    frames = stack.split(' <- ')
    closest_usb = next((f for f in frames if f.startswith('UsbSharp.')), '')
    dequeue_lock = (is_owner and not direct and closest_usb.startswith('UsbSharp.Benchmarks.TaskSessionAdapter.Run(')
                    and 'System.Threading.Channels.' not in stack)
    # Prefer the work that actually runs inside a continuation to its ambient caller.
    for frame in frames:
        method = frame.partition('(')[0]
        if 'WinUsbNative.WinUsb_' in method or 'MultiEndpointSession+Slot.Submit' in method or 'MultiEndpointSession+Slot.Result' in method or 'BindTransferExperiment' in method:
            return 'native-submit-result'
        if is_owner and ('MultiEndpointSession.Wait' in method or 'CanPipeWorkers.WaitForCompletion' in method):
            return 'owner-wait'
        if is_owner and ('MultiEndpointSession+Slot.get_IsCompleted' in method or direct and 'CanPending.get_IsCompleted' in method):
            return 'owner-dequeue-scan'
        if (not direct and not is_owner and in_loop and ('TaskSessionAdapter.Submit' in method or
                ('SetEvent' in method and 'g__Submit' in stack))):
            return 'submit-queue-wake'
        if ('TaskSessionAdapter.Return' in method or 'TaskSessionAdapter+Receipt.Result' in method or
                'TaskSessionAdapter+ResultSlot.Result' in method or 'CanPending.GetResult' in method):
            return 'consume-return'
        if not direct and (is_owner or in_loop) and ('CompletionSignal.' in method or 'System.Threading.Channels.' in method):
            return 'notify-resume'
        if dequeue_lock and ('Monitor.Enter' in method or 'Monitor.Exit' in method or 'Queue`1' in method and 'TryDequeue' in method):
            return 'owner-dequeue-scan'
        if 'CanLoopbackStream+Receiver.' in method or 'CanCredits.' in method or 'CanLoopbackStream.Encode' in method:
            return 'frame-work'
        if 'CanLoopbackStream+<MeasureAsync>' in method:
            return 'consumer-loop'  # shared loop body, including indistinguishable inlined work
        if 'TaskSessionAdapter.Run' in method:
            return 'owner-unsplit'  # Run contains submit, scan, notify and wait; no narrower frame
    if 'LowLevelLifoSemaphore' in stack or 'ThreadPoolWorkQueue.Dispatch' in stack or 'WorkerThread.WorkerDoWork' in stack:
        return 'pool-unsplit'  # cannot identify a particular consumer from its worker TID
    return 'other-sampled'


def pack(directory, dest):
    ledger = directory / 'diagnostic.jsonl'
    with ZipFile(dest, 'x', ZIP_DEFLATED) as z:
        z.write(ledger, ledger.name)
        for r in map(json.loads, ledger.read_bytes().splitlines()[1:]):
            if not r['hot']: continue
            etl = directory / r['etl']
            report = json.loads(etl.with_suffix('.resolved.json').read_bytes())
            report.pop('Groups')
            report['etlSha256'] = digest(etl)
            z.writestr(etl.stem+'.json', json.dumps(report))
            z.write(etl.with_suffix('.resolved.gz'), etl.stem+'.gz')


def analyze(archive):
    windows = {}
    details = {}
    with ZipFile(archive) as z:
        header, *rows = map(json.loads, z.read('diagnostic.jsonl').splitlines())
        expected = [(i,a,h) for i,order in enumerate(ORDERS,1) for a in order for h in (False, True)]
        if ([(r['block'],r['arm'],r['hot']) for r in rows] != expected or header['orders'] != list(ORDERS)
                or header['delivery'] != RECEIPT or header['config']['runtimeOptions']['configProperties'][KEY] != 0
                or header['profile'] != digest(PROFILE)):
            raise ValueError('Incomplete pairs, wrong profile or runtime configuration')
        if any(cold['pid'] != hot['pid'] for cold, hot in zip(rows[::2], rows[1::2])):
            raise ValueError('Process changed between warmup and hot window')
        for r in rows:
            check(r, header)
            if r['result']['Workload'] != rows[0]['result']['Workload'] or r['runtime'] != rows[0]['runtime']:
                raise ValueError('Changed workload or runtime')
            if not r['hot']: continue
            direct = r['arm'] == 'A'
            mode = 'direct' if direct else 'receipt'
            name = f"{r['block']}-{mode}"
            s = json.loads(z.read(name+'.json'))
            n = r['result']['WindowTransfers']
            if ((s['pid'],s['Mode'],s['Block'],s['Transfers'],s['EventsLost']) != (r['pid'],mode,r['block'],n,0)
                    or r['etl'] != name+'.etl' or r['mode'] != mode or s['OwnerTid'] <= 0):
                raise ValueError('Wrong PID, window, owner or denominator')
            counts, threads, consumers, subcounts = Counter(), Counter(), Counter(), Counter()
            for p in json.load(gzip.GzipFile(fileobj=io.BytesIO(z.read(name+'.gz')))):
                if p['Samples'] <= 0 or p['Tid'] <= 0: raise ValueError('Invalid sample')
                group = bucket(p,s['OwnerTid'],direct)
                counts[group] += p['Samples']
                if group == 'pool-unsplit' and 'LowLevelLifoSemaphore.Block' in p['Stack']:
                    subcounts['worker-block'] += p['Samples']
                if group == 'submit-queue-wake' and 'SetEvent' in p['Stack']:
                    subcounts['submit-set-event'] += p['Samples']
                if group == 'owner-dequeue-scan' and 'get_IsCompleted' in p['Stack']:
                    subcounts['poll-ready'] += p['Samples']
                threads[p['Tid']] += p['Samples']
                if consumer(p['Stack']) and 'Channels.AsyncOperation.SetCompletionAndInvokeContinuation' in p['Stack']:
                    consumers[p['Tid']] += p['Samples']
            if (threads != Counter({int(k):v for k,v in s['Threads'].items()}) or counts.total() != s['Samples']
                    or s['OwnerTid'] not in threads or not direct and not consumers):
                raise ValueError('Inconsistent joint thread / stack counts')
            us = Counter({k:v*s['IntervalUs']/n for k,v in counts.items()})
            process = cpu(r['result'])
            if not isclose(us.total(), s['SampledUs']) or not isclose(process,s['ProcessUs']):
                raise ValueError('CPU totals differ')
            us['sampling-residual'] = process - us.total()
            print(name, 'owner',s['OwnerTid'],'consumer continuation samples/TID',dict(consumers),
                  'N',n,'process/sampled/residual',*(round(v,3) for v in (process,s['SampledUs'],us['sampling-residual'])))
            windows[r['block'],r['arm']] = us
            details[r['block'],r['arm']] = Counter({k:v*s['IntervalUs']/n for k,v in subcounts.items()})
    def paired(key):
        return [windows[i,'B'][key]-windows[i,'A'][key] for i in range(1,5)]
    keys = set.union(*(set(v) for v in windows.values()))
    print('group | mean direct | mean receipt | mean paired delta | median delta | four paired deltas (us/transfer)')
    for k in sorted(keys,key=lambda k:mean(paired(k)),reverse=True):
        ds = paired(k)
        print(k,*(round(v,4) for v in [*(mean(windows[i,a][k] for i in range(1,5)) for a in 'AB'),mean(ds),median(ds),*ds]))
    total = [windows[i,'B'].total()-windows[i,'A'].total() for i in range(1,5)]
    for key in ('worker-block', 'submit-set-event', 'poll-ready'):
        print('subset', key, 'mean delta', round(mean(details[i,'B'][key]-details[i,'A'][key] for i in range(1,5)),4))
    print('process delta mean/median/pairs', *(round(v,4) for v in [mean(total),median(total),*total]))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('--pack', type=Path, metavar='TRACE_DIRECTORY')
    args = parser.parse_args()
    if args.pack: pack(args.pack,args.archive)
    analyze(args.archive)
