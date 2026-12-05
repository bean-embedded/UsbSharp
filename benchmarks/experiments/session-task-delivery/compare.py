"""Compare direct, cross-thread, public API and LibUsbDotNet delivery on the same board."""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
import sys
from tempfile import TemporaryDirectory

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / 'threadpool-spin'))
from study import APP, CLI, NATIVE, KEY, ORDERS, cpu, snapshot, validate_workload

BACKENDS = {
    'A': 'UsbSharp multi-endpoint session', 'B': 'UsbSharp session Task delivery',
    'C': 'UsbSharp', 'D': 'LibUsbDotNet 3.0.224 / libusb 1.0.30',
}


RECEIPT = 'scan-cancel-once'


def caller_for(arm, delivery):
    if arm == 'I': return 'indexed-wait-hit'
    if arm == 'H': return 'reuse-wait-hit'
    if arm == 'F': return 'fixed-consumer'
    if arm == 'A': return 'direct'
    if arm == 'B' and delivery == RECEIPT: return RECEIPT
    return 'when-any'


def check(row, header):
    arm, result = row['arm'], row['result']
    delivery = header.get('delivery', 'task')
    if arm == 'I':
        backend = 'UsbSharp session indexed wait hit'
    elif arm == 'H':
        backend = 'UsbSharp session wait hit'
    elif arm == 'F':
        backend = 'UsbSharp session fixed consumer'
    elif arm == 'B' and delivery == RECEIPT:
        backend = 'UsbSharp session scan cancel once'
    else:
        backend = BACKENDS[arm]
    if (result['Backend'] != backend or row['spin'] != 0 or row['dll'] != header['sha256']['UsbSharp.dll']
            or row['caller'] != caller_for(arm, delivery) or not row['runtime'].startswith('11.') or '原位定时及模式已读回' not in row['restored']):
        raise ValueError('Unexpected backend, caller, runtime setting, DLL or board readback')
    # Reuse the common frame, board counter and USB depth checks after checking the actual backend.
    control = 'C' if arm == 'D' else 'A'
    validate_workload(dict(arm=control, loop='when-any', hot=row['hot'],
                           result=dict(result, Backend=BACKENDS['D' if arm == 'D' else 'C'])))


def run(arm, config, block, header, probe_tid=False, probe_polls=False):
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith(('USBSHARP_', 'COMPLUS_THREADPOOL', 'DOTNET_THREADPOOL'))}
    if probe_tid: env['USBSHARP_CONSUMER_TID'] = '1'
    if probe_polls: env['USBSHARP_WAIT_POLLS'] = '1'
    cmd = [CLI if CLI.exists() else 'dotnet', 'exec', '--runtimeconfig', config, APP, '--spin-identity']
    caller = caller_for(arm, header['delivery'])
    if arm == 'A':
        cmd.extend(['--cpu-diff', 'session'])
    else:
        if arm == 'B' and caller == 'when-any': env['USBSHARP_SESSION_TASKS'] = '1'
        cmd.extend(['libusbdotnet', '8', NATIVE] if arm == 'D' else ['usbsharp', '8'])
        cmd.extend(['--read-depth', '4', '--caller-wait', caller])
    with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
        raw, _ = proc.communicate()
        try: text = raw.decode('utf8')
        except UnicodeDecodeError: text = raw.decode('mbcs')
        if proc.returncode: raise RuntimeError(text)
    lines = text.splitlines()
    ident = re.fullmatch(r'SpinIdentity=(\d+) Pid=(\d+) UsbSharp=([0-9A-F]+) Runtime=(\S+)', lines[0])
    reports = [json.loads(s) for s in lines if s.startswith('{')]
    restored = [s for s in lines if '原位定时及模式已读回' in s]
    if (not ident or int(ident[2]) != proc.pid or len(reports) != 2 or len(restored) != 2
            or [s for s in lines if s.startswith('CallerWait=')] != ([] if arm == 'A' else ['CallerWait='+caller])
            or any(s.startswith('CpuDiff=session ') for s in lines) != (arm == 'A')):
        raise ValueError(text)
    tids = [json.loads(line.split('=', 1)[1]) for line in lines if line.startswith('FixedConsumerTid=')]
    polls = [json.loads(line.split('=', 1)[1]) for line in lines if line.startswith('WaitPolls=')]
    if len(polls) != (2 if probe_polls else 0): raise ValueError('Unexpected wait poll report')
    if len(tids) != (2 if probe_tid else 0): raise ValueError('Unexpected consumer TID report')
    for j, result in enumerate(reports):
        row = dict(block=block, arm=arm, hot=bool(j), pid=proc.pid, dll=ident[3].lower(), runtime=ident[4],
                   spin=int(ident[1]), caller=caller, result=result, restored=restored[j])
        if probe_tid: row['consumer'] = tids[j]
        if probe_polls: row['polls'] = polls[j]
        check(row, header)
        yield row


def collect(path, delivery):
    cfg = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    cfg['runtimeOptions']['configProperties'][KEY] = 0
    header = dict(utc=datetime.now(timezone.utc).isoformat(), orders=ORDERS, delivery=delivery, sha256=snapshot(), config=cfg)
    with TemporaryDirectory() as tmp, path.open('x', encoding='utf8') as out:
        config = Path(tmp) / 'zero.runtimeconfig.json'
        config.write_text(json.dumps(cfg), encoding='utf8')
        print(json.dumps(header), file=out, flush=True)
        for i, order in enumerate(ORDERS, 1):
            for arm in order:
                for row in run(arm, config, i, header):
                    print(json.dumps(row, ensure_ascii=False), file=out, flush=True)
                    if row['hot']: print(f'{i} {arm} {cpu(row["result"]):.2f} us/transfer', flush=True)
        if snapshot() != header['sha256']: raise ValueError('Measured files changed')


def summarize(path, delivery):
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    if header.get('delivery', 'task') != delivery:
        raise ValueError('Wrong delivery mode for the selected experiment')
    expected = [(i,a,h) for i,order in enumerate(ORDERS,1) for a in order for h in (False,True)]
    spin = header['config']['runtimeOptions']['configProperties'][KEY]
    if (type(spin) != int or spin != 0 or tuple(header['orders']) != tuple(ORDERS)
            or [(r['block'],r['arm'],r['hot']) for r in rows] != expected):
        raise ValueError('Unexpected config or incomplete schedule')
    for r in rows:
        check(r, header)
        if r['runtime'] != rows[0]['runtime'] or r['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Runtime, board or channel configuration changed')
    if any(cold['pid'] != hot['pid'] for cold, hot in zip(rows[::2],rows[1::2])):
        raise ValueError('Warmup and hot window must belong to one process')
    runs = {(r['block'],r['arm']):r['result'] for r in rows if r['hot']}
    blocks = range(1,len(ORDERS)+1)
    for arm in BACKENDS:
        results = [runs[i,arm] for i in blocks]
        metrics = [cpu, lambda r:r['FramesPerSecond'], lambda r:r['RxP99Milliseconds'],
                   lambda r:r['DrainMilliseconds'], lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers']]
        print(arm, 'CPU us/transfer, frames/s, P99 ms, drain ms, B/transfer',
              *(round(median(fn(r) for r in results),4) for fn in metrics))
    comparisons = [('B-A', lambda a,b,c,d:b-a), ('D/C', lambda a,b,c,d:d/c)]
    if delivery == RECEIPT:
        comparisons.extend([('D/B', lambda a,b,c,d:d/b),
                            ('B - D/1.5 (us/transfer)', lambda a,b,c,d:b-d/1.5),
                            ('C - D/1.5 (us/transfer)', lambda a,b,c,d:c-d/1.5)])
    else:
        comparisons.append(('C-B', lambda a,b,c,d:c-b))
    for label,fn in comparisons:
        values = [fn(*(cpu(runs[i,arm]) for arm in 'ABCD')) for i in blocks]
        print(label, [round(v,4) for v in values], 'median', round(median(values),4))
    print('hot transfers', sum(r['WindowTransfers'] for r in runs.values()),
          'verified frames incl warmup', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    parser.add_argument('--slot-receipt', action='store_true', help='use #76 scan-cancel-once for arm B')
    args = parser.parse_args()
    delivery = RECEIPT if args.slot_receipt else 'task'
    if args.collect: collect(args.file, delivery)
    summarize(args.file, delivery)
