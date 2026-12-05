"""Paired board measurements of the caller wait loop and per-transfer result delivery."""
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
from study import APP, CLI, KEY, cpu, digest, validate_workload

SCHEDULE = [('cpu', order) for order in ('BN', 'NB', 'NB', 'BN', 'BN', 'NB')] + [('diagnostic', 'BN'), ('diagnostic', 'NB')]
CALLER = {'B': 'when-any', 'N': 'owner-scan', 'R': 'slot-receipt', 'W': 'scan-cancel-once'}
BACKEND = {'B': 'UsbSharp session Task delivery', 'N': 'UsbSharp session owner notification', 'R': 'UsbSharp session slot receipt', 'W': 'UsbSharp session scan cancel once'}


def hashes():
    files = [APP, APP.with_name('UsbSharp.dll'), APP.with_name('UsbSharp.Benchmarks.dll'), APP.with_suffix('.deps.json')]
    return {p.name: digest(p) for p in files}


def check(row, header):
    arm, result, probe = row['arm'], row['result'], row['probe']
    if (row['caller'] != CALLER[arm] or result['Backend'] != BACKEND[arm] or row['spin'] != 0
            or row['dll'] != header['sha256']['UsbSharp.dll'] or '原位定时及模式已读回' not in row['restored']):
        raise ValueError('Mismatched caller, backend, runtime setting, DLL or board readback')
    validate_workload(dict(arm='A', loop='when-any', hot=row['hot'], result=dict(result, Backend='UsbSharp')))
    if result['ProcessAllocatedBytes'] < 0 or not row['runtime'].startswith('11.'):
        raise ValueError('Invalid allocation counter or runtime')
    if row['phase'] == 'diagnostic':
        if (not probe or probe['Resumes'] <= 0 or min(probe['BeforeFirst'], probe['Harvested']) < 0
                or probe['BeforeFirst'] + probe['Harvested'] != probe['Completed'] or probe['Completed'] != result['WindowTransfers']):
            raise ValueError('Inconsistent resume counters')
        if any('W' in order for _, order in header['schedule']):
            if not (0 < probe['ObservedPendingReads'] <= probe['QueuedReads'] <= probe['ChannelReads']):
                raise ValueError('Inconsistent channel read counters')
    elif probe is not None:
        raise ValueError('Diagnostic probe enabled in CPU measurement')


def run(block, phase, arm, config, header):
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith(('USBSHARP_', 'COMPLUS_THREADPOOL', 'DOTNET_THREADPOOL'))}
    if arm == 'B': env['USBSHARP_SESSION_TASKS'] = '1'
    diagnostic = phase == 'diagnostic'
    if diagnostic: env['USBSHARP_RESUME_PROBE'] = '1'
    cmd = [CLI if CLI.exists() else 'dotnet', 'exec', '--runtimeconfig', config, APP, '--spin-identity',
           'usbsharp', '8', '--read-depth', '4', '--caller-wait', CALLER[arm]]
    with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
        raw, _ = proc.communicate()
        try: text = raw.decode('utf8')
        except UnicodeDecodeError: text = raw.decode('mbcs')
        if proc.returncode: raise RuntimeError(text)
    lines = text.splitlines()
    identity = re.fullmatch(r'SpinIdentity=(\d+) Pid=(\d+) UsbSharp=([0-9A-F]+) Runtime=(\S+)', lines[0])
    reports = [json.loads(s) for s in lines if s.startswith('{')]
    probes = [json.loads(s.removeprefix('ConsumerResumes=')) for s in lines if s.startswith('ConsumerResumes=')]
    restored = [s for s in lines if '原位定时及模式已读回' in s]
    if (not identity or int(identity[2]) != proc.pid or lines.count('CallerWait='+CALLER[arm]) != 1
            or len(reports) != 2 or len(restored) != 2 or len(probes) != (2 if diagnostic else 0)):
        raise ValueError(text)
    for j, result in enumerate(reports):
        row = dict(block=block, phase=phase, arm=arm, caller=CALLER[arm], pid=proc.pid, hot=bool(j),
                   runtime=identity[4], spin=int(identity[1]), dll=identity[3].lower(), result=result,
                   probe=probes[j] if diagnostic else None, restored=restored[j])
        check(row, header)
        yield row


def collect(path, schedule):
    cfg = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    cfg['runtimeOptions']['configProperties'][KEY] = 0
    header = dict(utc=datetime.now(timezone.utc).isoformat(), schedule=schedule, sha256=hashes(), config=cfg)
    with TemporaryDirectory() as tmp, path.open('x', encoding='utf8') as log:
        config = Path(tmp)/'zero.runtimeconfig.json'
        config.write_text(json.dumps(cfg), encoding='utf8')
        print(json.dumps(header), file=log, flush=True)
        for i, (phase, order) in enumerate(schedule, 1):
            for arm in order:
                for row in run(i, phase, arm, config, header):
                    print(json.dumps(row, ensure_ascii=False), file=log, flush=True)
                    if row['hot']: print(i, phase, arm, round(cpu(row['result']), 3), flush=True)
        if hashes() != header['sha256']: raise ValueError('Binaries changed')


def summarize(path, schedule):
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    expected = [(i,p,a,h) for i,(p,o) in enumerate(schedule,1) for a in o for h in (False,True)]
    spin = header['config']['runtimeOptions']['configProperties'][KEY]
    if (type(spin) != int or spin != 0 or header['schedule'] != [list(s) for s in schedule]
            or [(r['block'], r['phase'],r['arm'],r['hot']) for r in rows] != expected): raise ValueError('Invalid config or schedule')
    for r in rows:
        check(r, header)
        if r['runtime'] != rows[0]['runtime'] or r['result']['Workload'] != rows[0]['result']['Workload']:
            raise ValueError('Runtime or device workload changed')
    if any(a['pid'] != b['pid'] for a,b in zip(rows[::2],rows[1::2])): raise ValueError('PID changed between windows')
    hot = {(r['block'],r['arm']):r for r in rows if r['hot']}
    main = [i for i,(phase,order) in enumerate(schedule,1) if phase == 'cpu']
    arms = schedule[0][1]
    for metric, fn in [('CPU us',cpu),('managed B/transfer',lambda r:r['ProcessAllocatedBytes']/r['WindowTransfers']),('frames/s',lambda r:r['FramesPerSecond']),('P99 ms',lambda r:r['RxP99Milliseconds']),('drain ms',lambda r:r['DrainMilliseconds'])]:
        b,n = ([fn(hot[i,a]['result']) for i in main] for a in arms)
        delta = [x-y for x,y in zip(b,n)]
        print(metric, f'{arms[0]}, {arms[1]}, {arms[0]}-{arms[1]}', *(round(median(v),4) for v in [b,n,delta]), 'pairs', [round(v,4) for v in delta])
    for (i,a), r in hot.items():
        if p := r['probe']:
            print('diagnostic', i, a, 'resumes/10k and harvest/resume', round(10000*p['Resumes']/p['Completed'],2),round(p['Harvested']/p['Resumes'],4),p)
    for arm in arms:
        observations = [row['probe'] for row in hot.values() if row['phase'] == 'diagnostic' and row['arm'] == arm]
        resumes = sum(p['Resumes'] for p in observations)
        transfers = sum(p['Completed'] for p in observations)
        harvested = sum(p['Harvested'] for p in observations)
        if 'W' in arms:
            queued = sum(p['QueuedReads'] for p in observations)
            print('channel queued reads', arm, queued, 'per 10k', round(10000 * queued / transfers, 2),
                  'probe-predicted B/transfer', round((96 if arm == 'R' else 0) * queued / transfers, 4))
        print('pooled diagnostic', arm, 'resumes per 10k', round(10000 * resumes / transfers, 2),
              'harvest per resume', round(harvested / resumes, 4))
    print('verified frames including warmup', sum(r['result']['RxVerified'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--scan-cancel', action='store_true', help='pair per-read (R) with per-loop (W) cancellation')
    mode.add_argument('--slot-receipt', action='store_true', help='pair owner-scan Tasks (N) with slot receipts (R)')
    args = parser.parse_args()
    arms = "RW" if args.scan_cancel else "NR" if args.slot_receipt else "BN"
    schedule = [(p, o.translate(str.maketrans("BN", arms))) for p,o in SCHEDULE]
    if args.collect: collect(args.file, schedule)
    summarize(args.file, schedule)
