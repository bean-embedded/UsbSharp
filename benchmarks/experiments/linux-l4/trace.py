"""Separate query diagnostics. Count calls, never infer CPU time from traced wall time."""
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

from board import locate, require
from run import sha

require(os.geteuid() != 0, 'run unprivileged')
bus, node = locate()
for backend, cmd in [('A', ['./usbfs']), ('B', ['./libusb']), ('Y', ['dotnet', 'candidate/LinuxPerf.dll'])]:
    with tempfile.TemporaryDirectory() as tmp:
        raw = Path(tmp)/'trace'
        result = subprocess.run(['strace','-f','-qq','-yy','-e','trace=ioctl,poll,read,write,futex','-o',raw,
                                 *cmd,'query',str(bus),str(node),'256','1792','0'],
                                stdout=subprocess.PIPE, text=True, check=True, timeout=45)
        warm, first, hot, drain = map(json.loads, result.stdout.splitlines())
        require([warm['count'], hot['count'], first['canceled'], drain['canceled']] == [256,1792,1,1],
                'incomplete diagnostic')
        lines = raw.read_text(errors='replace').splitlines()
        def count(pattern):
            match = re.compile(pattern).search
            return sum(bool(match(line)) for line in lines)
        entry = dict(backend=backend, queries=2048, silentReads=3,
                     binary=sha('candidate/UsbSharp.dll' if backend == 'Y' else cmd[0]),
                     submit=count(r'USBDEVFS_SUBMITURB\b'), discard=count(r'USBDEVFS_DISCARDURB\b'),
                     reap=count(r'USBDEVFS_REAPURBNDELAY\b'), futex=count(r'\bfutex\('),
                     poll=count(r'\bpoll\('), eventWrite=count(r'\bwrite\(\d+<anon_inode:\[eventfd\]>'),
                     eventRead=count(r'\bread\(\d+<anon_inode:\[eventfd\]>'))
        require(entry['submit'] == 4099 and entry['discard'] == 3 and entry['reap'] >= 4099, entry)
        print(json.dumps(entry), flush=True)
