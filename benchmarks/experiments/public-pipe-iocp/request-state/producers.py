"""Run/read matched 1- and 4-producer GET_VERSION windows at fixed total depth 4."""
import argparse
import hashlib
import json
import subprocess
from pathlib import Path
from statistics import median

ORDERS = ('AB', 'BA', 'BA', 'AB', 'AB', 'BA')
COUNT = 16384


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def collect(args):
    builds = {'A': args.baseline, 'B': args.candidate}
    identity = {v: digest(d / 'UsbSharp.dll') for v, d in builds.items()}
    inputs = {p.name: digest(p) for p in builds['A'].glob('Producers.*') if p.suffix in ('.dll', '.json')}
    for name, sha in inputs.items():
        if digest(builds['B'] / name) != sha:
            raise ValueError('Both variants need the same workload binary and host config')
    config = json.loads((builds['A'] / 'Producers.runtimeconfig.json').read_bytes())
    with args.file.open('x', encoding='utf8') as out:
        print(json.dumps(dict(orders=ORDERS, hashes=identity, inputs=inputs, config=config)), file=out)
        for block, order in enumerate(ORDERS, 1):
            for n in ((1, 4) if block % 2 else (4, 1)):
                for v in order:
                    exe = builds[v] / 'Producers.dll'
                    result = subprocess.run([args.dotnet, exe, str(n), str(COUNT)], check=True, stdout=subprocess.PIPE,
                                            encoding='utf8', timeout=45)
                    warm, hot = map(json.loads, result.stdout.splitlines())
                    print(json.dumps(dict(block=block, variant=v, warm=warm, hot=hot)), file=out, flush=True)
                    print(block, n, v, round(hot['cpuUs'], 2), flush=True)


def report(file):
    header, *rows = map(json.loads, file.read_bytes().splitlines())
    board = Path(__file__).with_name('loopback.jsonl')
    hashes = json.loads(board.read_bytes().splitlines()[0])['sha256']
    props = header['config']['runtimeOptions']['configProperties']
    if (header['orders'] != list(ORDERS) or any(header['hashes'][v] != hashes[v]['UsbSharp.dll'] for v in 'AB')
            or props['UsbSharp.WinUsb.UseThreadPoolIo'] is not True or props['System.Threading.ThreadPool.UnfairSemaphoreSpinLimit'] != 0):
        raise ValueError('Unexpected binary or runtime configuration')
    expected = [(b,n,v) for b,order in enumerate(ORDERS,1) for n in ((1,4) if b%2 else (4,1)) for v in order]
    if [(r['block'],r['hot']['producers'],r['variant']) for r in rows] != expected:
        raise ValueError('Unexpected run order')
    for row in rows:
        n = row['hot']['producers']
        for window, count in [('warm',1024),('hot',COUNT)]:
            result = row[window]
            if (result['queries'] != count or result['depth'] != 4 or result['producers'] != n or
                    result['verified'] != [count // n] * n or len(set(result['tids'])) != n or
                    result['sha'].lower() != header['hashes'][row['variant']] or result['firmware'] != rows[0]['hot']['firmware']):
                raise ValueError('Bad identity, producer count or replies')
    for n in (1, 4):
        for metric in ('cpuUs','bytesPerUsb','qps','p99Us'):
            a,b = [[r['hot'][metric] for r in rows if r['hot']['producers']==n and r['variant']==v] for v in 'AB']
            d = [y-x for x,y in zip(a,b)]
            print(n, metric, *(round(median(values),3) for values in (a,b,d)), [round(i,3) for i in d])
    print('Verified responses', sum(r['warm']['queries']+r['hot']['queries'] for r in rows))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file', type=Path)
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--candidate', type=Path)
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    if args.candidate:
        collect(args)
    report(args.file)
