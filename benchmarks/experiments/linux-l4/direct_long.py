"""Additional diagnostic after observing tiered compilation in the short windows."""
from pathlib import Path
from direct_profile import ORDER
from direct_study import binaries
from run import collect, parse_args

COUNTS = {'query': (65536, 32768), 'can': (56000, 42000)}


if __name__ == '__main__':
    args = parse_args(groups=len(ORDER))
    collect(args, COUNTS[args.mode], ORDER[args.group-1],
            dict(hashes=binaries('dcpu', 'LinuxPerf', 'QD', original=False)),
            {k: (Path('dcpu')/k, 'C') for k in 'QD'})
