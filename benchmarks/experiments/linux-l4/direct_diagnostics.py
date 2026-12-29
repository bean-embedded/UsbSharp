"""Control and direct variants differ only in the experiment switch."""
import argparse
import json
import os
from pathlib import Path

from board import locate, require
from direct_study import binaries
from direct_profile import ORDER
from queue_cancel import collect
from queue_trace import trace

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['cancel', 'trace'])
    args = parser.parse_args()
    require(os.geteuid() != 0, 'run unprivileged')
    roots = {k: Path('direct')/k for k in 'QD'}
    bus, addr = locate()
    if args.action == 'cancel':
        collect(roots, ORDER, binaries('direct', 'Drain', 'QD'))
    else:
        hashes = binaries('direct', 'LinuxPerf', 'QD')
        for label in 'QDDQ':
            print(json.dumps(trace(label, bus, addr, hashes[label], roots)), flush=True)
