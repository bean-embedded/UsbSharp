"""Supplemental completion diagnostics, independent of the throughput processes."""
import argparse
import json
import os
from pathlib import Path
import subprocess

from board import locate, require
from fixed_study import ORDER, binaries
from queue_trace import trace


def drain(bus, node, root='fixed-drain', orders=ORDER, labels='ABC'):
    hashes = binaries(root, labels=labels)
    for group, order in enumerate(orders, 1):
        for depth in (1, 4):
            for label in order:
                app = Path(root)/label/'LinuxPerf.dll'
                result = json.loads(subprocess.check_output(
                    ['dotnet', app, f'/dev/bus/usb/{bus:03}/{node:03}', str(depth)], timeout=35, text=True))
                require(result['depth'] == depth and result['mode'] == label and len(result['ns']) == 128,
                        'invalid cancellation series')
                print(json.dumps(dict(group=group, hashes=hashes, **result), separators=(',', ':')), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['cancel', 'trace'])
    args = parser.parse_args()
    require(os.geteuid() != 0, 'run unprivileged')
    bus, node = locate()
    if args.action == 'cancel':
        drain(bus, node)
    else:
        roots = {k:Path('fixed')/k for k in 'ABC'}
        hashes = binaries('fixed')
        for label in 'ABCCBA':
            print(json.dumps(dict(**trace(label, bus, node, hashes['UsbSharp.dll'], roots), hashes=hashes)), flush=True)
