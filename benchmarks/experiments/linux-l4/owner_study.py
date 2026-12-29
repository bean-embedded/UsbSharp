"""One process per variant, three managed variants share the entire USB library."""
from pathlib import Path
from fixed_study import prepare, binaries
from run import collect, parse_args, sha

# Each of the five treatments occupies each position once, followed by
# the reversed squares: each ordered predecessor pair occurs twice.
LABELS = 'ABCRS'
ORDER = tuple(''.join(LABELS[(i+j) % 5] for j in (0,1,4,2,3)) for i in range(5))
ORDER += tuple(s[::-1] for s in ORDER)
COUNTS = {'query': (32768, 32768), 'can': (35000, 28000)}


def setup(build):
    for kind in ['main', 'profile', 'drain']:
        target = 'owner-' + kind
        prepare(Path(build)/kind, target, labels='CRS')
        print(kind, binaries(target, labels='CRS'))


def run(kind, order, counts, labels):
    args = parse_args(pilot=True, groups=len(order))
    sizes = counts[args.mode] if not args.pilot else ((700,3500) if args.mode == 'can' else (1024,4096))
    root = Path('owner-'+kind)
    hashes = binaries(root, labels='CRS')
    if 'A' in labels:
        hashes.update({k:sha(k) for k in ('usbfs','libusb')})
    collect(args, sizes, order[args.group-1], dict(hashes=hashes, pilot=args.pilot),
            {k:(root/k, k if k in 'AB' else 'C') for k in labels})


if __name__ == '__main__':
    run('main', ORDER, COUNTS, LABELS)
