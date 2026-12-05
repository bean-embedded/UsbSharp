"""Compare per-transfer and per-generation alternate setting checks under zero spin."""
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

# First demonstrate the query counts. Both orders are balanced in the CPU series.
SCHEDULE = [('count', 'AB'), ('count', 'BA')] + [('cpu', order) for order in ('AB','BA','BA','AB','AB','BA')]
MODES = {'A': 'native', 'B': 'reuse'}


def build_hashes():
    return {p.name: digest(p) for p in (APP, APP.with_name('UsbSharp.dll'), APP.with_name('UsbSharp.Benchmarks.dll'), APP.with_suffix('.deps.json'))}


def collect(path):
    with TemporaryDirectory() as tmp, path.open('x', encoding='utf8') as out:
        config = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
        config['runtimeOptions']['configProperties'][KEY] = 0
        host = Path(tmp) / 'zero.runtimeconfig.json'
        host.write_text(json.dumps(config), encoding='utf8')
        hashes = build_hashes()
        print(json.dumps(dict(utc=datetime.now(timezone.utc).isoformat(), schedule=SCHEDULE, sha256=hashes, runtimeconfig=config)), file=out, flush=True)
        for block, (phase, order) in enumerate(SCHEDULE, 1):
            for arm in order:
                mode = MODES[arm]
                env = {k:v for k,v in os.environ.items() if not k.upper().startswith(('USBSHARP_', 'COMPLUS_THREADPOOL', 'DOTNET_THREADPOOL'))}
                env['USBSHARP_ALT_QUERY'] = mode
                if phase == 'count': env['USBSHARP_COUNT_ALT_QUERY'] = '1'
                cmd = [CLI if CLI.exists() else 'dotnet', 'exec', '--runtimeconfig', host, APP, '--spin-identity', 'usbsharp', '8', '--read-depth', '4', '--caller-wait', 'when-any']
                with subprocess.Popen(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
                    raw, _ = proc.communicate()
                    try: text = raw.decode('utf8')
                    except UnicodeDecodeError: text = raw.decode('mbcs')
                    if proc.returncode: raise RuntimeError(text)
                lines = text.splitlines()
                ident = re.fullmatch(r'SpinIdentity=(\d+) Pid=(\d+) UsbSharp=([0-9A-F]+) Runtime=(\S+)', lines[0])
                if not ident or ident[1] != '0' or int(ident[2]) != proc.pid or ident[3].lower() != hashes['UsbSharp.dll']:
                    raise ValueError(text)
                results = [json.loads(s) for s in lines if s.startswith('{')]
                settings = [json.loads(s.removeprefix('AlternateStudy=')) for s in lines if s.startswith('AlternateStudy=')]
                counts = [dict(before=int(m[1]), window=int(m[2])) for s in lines if (m := re.fullmatch(r'AlternateQueries Before=(\d+) Window=(\d+)', s))]
                restored = [s for s in lines if '原位定时及模式已读回' in s]
                if (len(results),len(settings),len(restored),len(counts),lines.count('CallerWait=when-any')) != (2,2,2,2 if phase=='count' else 0,1):
                    raise ValueError(text)
                for j, result in enumerate(results):
                    row = dict(block=block, phase=phase, mode=mode, hot=bool(j), pid=proc.pid, spin=int(ident[1]), runtime=ident[4],
                               dll=ident[3].lower(), config=settings[j], queries=counts[j] if counts else None, result=result, restored=restored[j])
                    check(row, hashes)
                    print(json.dumps(row, ensure_ascii=False), file=out, flush=True)
                print(block, phase, mode, round(cpu(results[1]),2), counts[-1] if counts else '', flush=True)
        if hashes != build_hashes(): raise ValueError('Measured files changed')


def check(row, hashes):
    validate_workload(dict(arm='A', loop='when-any', hot=row['hot'], result=row['result']))
    if row['config']['Mode'] != row['mode'] or row['config']['Counted'] != (row['phase']=='count'):
        raise ValueError('Unexpected query strategy')
    if row['dll'] != hashes['UsbSharp.dll'] or row['spin'] != 0 or '原位定时及模式已读回' not in row['restored']:
        raise ValueError('Wrong DLL, spin setting or missing board readback')
    q = row['queries']
    if row['phase']=='count':
        if q is None or q['before'] <= 0 or (row['mode']=='native' and q['window']<=0):
            raise ValueError('Missing native query observations')
    elif q is not None:
        raise ValueError('Counter enabled in CPU measurement')


def summarize(path):
    header, *rows = map(json.loads, path.read_bytes().splitlines())
    spin = header['runtimeconfig']['runtimeOptions']['configProperties'][KEY]
    if type(spin) is not int or spin != 0:
        raise ValueError('Expected numeric zero spin in the host config')
    if header['schedule'] != [list(s) for s in SCHEDULE] or [(r['block'],r['phase'],r['mode'],r['hot']) for r in rows] != [
            (i,phase,MODES[a],hot) for i,(phase,order) in enumerate(SCHEDULE,1) for a in order for hot in (False,True)]:
        raise ValueError('Missing or misordered windows')
    for row in rows:
        check(row,header['sha256'])
        if (row['runtime'] != rows[0]['runtime'] or row['result']['Workload'] != rows[0]['result']['Workload']
                or row['config']['Descriptor'] != rows[0]['config']['Descriptor']):
            raise ValueError('Changed runtime, descriptor or workload')
    for cold, hot_row in zip(rows[::2], rows[1::2]):
        if cold['pid'] != hot_row['pid']:
            raise ValueError('Warmup and measurement came from different processes')
    print('Active configuration:', rows[0]['config']['Configuration'], rows[0]['config']['Descriptor'])
    for row in rows:
        if row['phase']=='count' and row['hot']:
            print('queries', row['block'],row['mode'], row['queries'], 'completed',row['result']['WindowTransfers'])
    hot = {(r['block'],r['mode']):r['result'] for r in rows if r['phase']=='cpu' and r['hot']}
    blocks = sorted({i for i,mode in hot})
    for key, func in [('CPU us/transfer',cpu),('frames/s',lambda v:v['FramesPerSecond']),('read P99 ms',lambda v:v['RxP99Milliseconds']),('drain ms',lambda v:v['DrainMilliseconds'])]:
        a = [func(hot[i,'native']) for i in blocks]
        b = [func(hot[i,'reuse']) for i in blocks]
        delta = [x-y for x,y in zip(a,b)]
        print(key, 'native/reuse/paired native-reuse:', *(round(median(v),4) for v in (a,b,delta)), 'pairs', [round(v,4) for v in delta])
    print('verified frames including warmup',sum(row['result']['RxVerified'] for row in rows))


if __name__=='__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--collect', action='store_true')
    args = parser.parse_args()
    if args.collect: collect(args.file)
    summarize(args.file)
