"""C=Task, E=receipt with eager cancellation, R=receipt with deferred cancellation."""
import json
import os
from pathlib import Path
import shutil
import subprocess
from board import locate, require
from fixed_study import prepare, binaries, COUNTS
from run import collect, parse_args, sha

ORDER = ('CER','ERC','RCE','REC','CRE','ECR')


def setup(build, initial):
    for kind in ['main','drain','profile']:
        root = Path('deferred-'+kind)
        prepare(Path(build)/kind, root, labels='CR')
        if kind != 'profile':
            shutil.copytree(root/'R',root/'E')
            shutil.copyfile(Path(initial)/'UsbSharp.dll',root/'E'/'UsbSharp.dll')
            print(kind, check(root))
        else:
            print(kind, binaries(root,labels='CR'))


def check(root):
    hashes = binaries(root, labels='CR')
    for file in ['LinuxPerf.dll','LinuxPerf.deps.json','LinuxPerf.runtimeconfig.json']:
        require(sha(root/'E'/file)==sha(root/'R'/file), 'eager caller differs')
    hashes['eager'] = sha(root/'E'/'UsbSharp.dll')
    require(hashes['eager'] != hashes['UsbSharp.dll'], 'incorrect eager library')
    return hashes


def drains():
    require(os.geteuid()!=0,'run unprivileged')
    bus, node = locate()
    root = Path('deferred-drain')
    hashes = check(root)
    for index, order in enumerate(ORDER, 1):
        for depth in (1,4):
            for label in order:
                app = root/label/'LinuxPerf.dll'
                row = json.loads(subprocess.check_output(
                    ['dotnet',app,f'/dev/bus/usb/{bus:03}/{node:03}',str(depth)], timeout=35, text=True))
                require(row['mode']==('C' if label=='C' else 'R') and row['depth']==depth, 'drain mode')
                print(json.dumps(dict(group=index, label=label, hashes=hashes, **row), separators=(',',':')),flush=True)


if __name__ == '__main__':
    args = parse_args()
    root = Path('deferred-main')
    collect(args, COUNTS[args.mode], ORDER[args.group-1], dict(hashes=check(root)),
            {k:(root/k,'C') for k in 'CER'})
