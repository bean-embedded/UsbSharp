"""Same DLL and submission path. A=await, B=blocking Task, C=retained notification."""
import json
from pathlib import Path
import shutil

from direct_study import SWITCH
from run import collect, parse_args, require, sha

ORDER = ('ABC', 'BCA', 'CAB', 'CBA', 'ACB', 'BAC')
COUNTS = {'query': (32768, 32768), 'can': (35000, 28000)}
MODE = 'LinuxPerf.Consumer'


def prepare(src, dest, app='LinuxPerf', labels='ABC'):
    for label in labels:
        folder = Path(dest)/label
        folder.mkdir(parents=True, exist_ok=False)
        for name in ('UsbSharp.dll', app+'.dll', app+'.deps.json'):
            shutil.copyfile(Path(src)/name, folder/name)
        name = app+'.runtimeconfig.json'
        cfg = json.loads((Path(src)/name).read_bytes())
        props = cfg['runtimeOptions']['configProperties']
        props[SWITCH] = True
        props[MODE] = label
        (folder/name).write_text(json.dumps(cfg))


def binaries(root, app='LinuxPerf', labels='ABC'):
    hashes, configs = {}, []
    for label in labels:
        folder = Path(root)/label
        for name in ('UsbSharp.dll', app+'.dll', app+'.deps.json'):
            digest = sha(folder/name)
            require(hashes.setdefault(name, digest) == digest, 'mixed assemblies')
        path = folder/(app+'.runtimeconfig.json')
        cfg = json.loads(path.read_bytes())
        props = cfg['runtimeOptions']['configProperties']
        require(props.pop(MODE) == label and props.get(SWITCH) is True and
                props['System.Threading.ThreadPool.UnfairSemaphoreSpinLimit'] == 0, 'host mismatch')
        configs.append(cfg)
        hashes[label+'Config'] = sha(path)
    require(all(cfg == configs[0] for cfg in configs), 'other host settings changed')
    return hashes


def run(root, orders=ORDER, counts=COUNTS):
    args = parse_args(pilot=True, groups=len(orders))
    sizes = counts[args.mode] if not args.pilot else ((700, 3500) if args.mode == 'can' else (1024,4096))
    collect(args, sizes, orders[args.group-1], dict(hashes=binaries(root), pilot=args.pilot),
            {k:(Path(root)/k, 'C') for k in 'ABC'})


if __name__ == '__main__':
    run('fixed')
