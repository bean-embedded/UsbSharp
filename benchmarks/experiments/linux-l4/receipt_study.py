"""Paired Task and receipt windows using a single library and fixed consumer."""
from pathlib import Path
from fixed_study import binaries, prepare, COUNTS
from run import collect, parse_args

ORDER = ('CR', 'RC', 'RC', 'CR', 'RC', 'CR', 'CR', 'RC')


def setup(build):
    for kind in ['main', 'profile', 'drain']:
        path = 'receipt-' + kind
        prepare(Path(build)/kind, path, labels='CR')
        print(path, binaries(path, labels='CR'))


def run(kind, order, counts, prefix='receipt-'):
    args = parse_args(pilot=True, groups=len(order))
    sizes = counts[args.mode] if not args.pilot else ((700, 3500) if args.mode == 'can' else (1024,4096))
    root = Path(prefix + kind)
    collect(args, sizes, order[args.group-1], dict(hashes=binaries(root, labels='CR'), pilot=args.pilot),
            {k:(root/k, 'C') for k in 'CR'})


if __name__ == '__main__':
    run('main', ORDER, COUNTS)
