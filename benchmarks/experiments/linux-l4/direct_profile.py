"""Paired diagnostics. No strace while collecting per-thread CPU clocks."""
from pathlib import Path
from direct_study import COUNTS, binaries
from run import collect, parse_args

ORDER = ('QD', 'DQ', 'DQ', 'QD')


if __name__ == '__main__':
    args = parse_args(groups=len(ORDER))
    hashes = binaries('dcpu', 'LinuxPerf', 'QD', original=False)
    collect(args, COUNTS[args.mode], ORDER[args.group-1], dict(hashes=hashes),
            {k: (Path('dcpu')/k, 'C') for k in 'QD'})
