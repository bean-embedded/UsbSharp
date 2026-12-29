"""Diagnostic only. Trace the four queue builds with the same short query caller."""
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from board import locate, require
from queue_study import ROOTS, binaries


def count_calls(lines):
    # strace -f can print only the ioctl name on the first line. Complete
    # the entry with the matching TID before reading the URB argument.
    unfinished = {}
    addresses = set()
    calls = dict(submit=0, discard=0, reap=0, wake=0, read=0, poll=0, futex=0)
    for line in lines:
        tid, call = line.split(' ', 1)
        call = call.lstrip()
        if call.endswith(' <unfinished ...>'):
            unfinished[tid] = call[:-len(' <unfinished ...>')]
            continue
        if call.startswith('<... '):
            call = unfinished.pop(tid) + call.split('resumed>', 1)[1]
        if call.startswith('ioctl('):
            if 'USBDEVFS_SUBMITURB' in call:
                m = re.search(r'USBDEVFS_SUBMITURB,\s*(0x[0-9a-f]+)\)\s+= 0$', call)
                require(m, 'unparsed or failed submit')
                addresses.add(m[1])
                calls['submit'] += 1
            elif 'USBDEVFS_DISCARDURB' in call:
                calls['discard'] += 1
            elif 'USBDEVFS_REAPURBNDELAY' in call:
                calls['reap'] += 1
        elif re.match(r'(read|write)\(\d+<anon_inode:\[eventfd\]>', call):
            require(re.search(r'=\s+8$', call), 'short eventfd operation')
            calls['read' if call.startswith('read') else 'wake'] += 1
        elif call.startswith('poll('):
            calls['poll'] += 1
        elif call.startswith('futex('):
            calls['futex'] += 1
    # A malloc/free implementation may reuse the same address too.
    return dict(**calls, addresses=len(addresses))


def trace(label, bus, addr, digest, roots=ROOTS):
    with tempfile.TemporaryDirectory() as tmp:
        file = Path(tmp)/'trace'
        cmd = ['strace', '-f', '-qq', '-yy', '-e', 'trace=ioctl,poll,read,write,futex', '-o', file,
               'dotnet', roots[label]/'LinuxPerf.dll', 'query', str(bus), str(addr), '256', '1792', '0']
        proc = subprocess.run(cmd, stdout=subprocess.PIPE, text=True, check=True, timeout=45)
        warm, first, hot, drain = map(json.loads, proc.stdout.splitlines())
        require([warm['count'],hot['count'],first['canceled'],drain['canceled']] == [256,1792,1,1],
                'incomplete diagnostic')
        calls = count_calls(file.read_text(errors='replace').splitlines())
        require(calls['submit'] == 4099 and calls['discard'] == 3 and calls['reap'] >= 4099, calls)
        return dict(label=label, binary=digest, **calls)


if __name__ == '__main__':
    require(os.geteuid() != 0, 'run unprivileged')
    bus, addr = locate()
    hashes = binaries()
    for label in 'ABCDDCBA':
        print(json.dumps(trace(label, bus, addr, hashes[label])), flush=True)
