"""Idle cancellation and independent syscall/TID diagnostics for the single owner."""
import argparse
import json
import os
from pathlib import Path

from board import locate, require
from fixed_diagnostics import drain
from fixed_study import binaries
from queue_trace import trace

ORDER = ('CRS','RSC','SCR','SRC','CSR','RCS')

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('cancel','trace'))
    args = parser.parse_args()
    require(os.geteuid() != 0, 'run unprivileged')
    bus, node = locate()
    if args.action == 'cancel':
        drain(bus, node, root='owner-drain', orders=ORDER, labels='CRS')
    else:
        roots = {k:Path('owner-main')/k for k in 'CRS'}
        hashes = binaries('owner-main',labels='CRS')
        for label in 'RSSR':
            entry = trace(label, bus, node, hashes['UsbSharp.dll'], roots, record_owner=True)
            print(json.dumps(dict(**entry, hashes=hashes)),flush=True)
