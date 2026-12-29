"""Repeated silent cancellation, independent from the throughput windows."""
import json
import os
from pathlib import Path
import subprocess
from board import locate, require
from queue_study import ORDER, ROOTS, binaries
from run import sha


def collect(roots=ROOTS, orders=ORDER[:4], hashes=None):
    require(os.geteuid() != 0, 'run unprivileged')
    bus, node = locate()
    path = f'/dev/bus/usb/{bus:03}/{node:03}'
    if hashes is None:
        hashes = binaries()
    for file in ['Drain.dll', 'Drain.deps.json', 'Drain.runtimeconfig.json']:
        if file == 'Drain.runtimeconfig.json' and 'DConfig' in hashes:
            continue  # direct_study.binaries checks the differing switch
        same = {sha(folder/file) for folder in roots.values()}
        require(len(same) == 1, 'inconsistent cancellation caller')
        hashes[file] = same.pop()
    for group, order in enumerate(orders, 1):
        for depth in (1, 4):
            for label in order:
                app = roots[label]/'Drain.dll'
                output = subprocess.check_output(['dotnet', app, path, str(depth)], timeout=30, text=True)
                result = json.loads(output)
                require(result['depth'] == depth and len(result['ns']) == 128, 'wrong count')
                print(json.dumps(dict(group=group, label=label, library=hashes[label], caller=hashes['Drain.dll'],
                                      **result), separators=(',', ':')), flush=True)


if __name__ == '__main__':
    collect()
