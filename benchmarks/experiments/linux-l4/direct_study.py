"""Six orders of the original assembly (A), current queue (Q) and direct submission (D)."""
import json
from pathlib import Path

from run import BIN, collect, parse_args, require, sha

ORDER = ('AQD', 'QDA', 'DAQ', 'DQA', 'ADQ', 'QAD')
COUNTS = {'query': (8192, 24576), 'can': (7000, 28000)}
SWITCH = 'UsbSharp.Linux.ExperimentalDirectSubmit'


def binaries(root='direct', app='LinuxPerf', labels='AQD', original=True):
    hashes = {}
    configs = []
    for label in labels:
        folder = Path(root)/label
        for suffix in ['dll', 'deps.json']:
            name = f'{app}.{suffix}'
            digest = sha(folder/name)
            require(hashes.setdefault(name, digest) == digest, 'caller changed')
        cfg = folder/f'{app}.runtimeconfig.json'
        config = json.loads(cfg.read_bytes())
        props = config['runtimeOptions']['configProperties']
        require(props.pop(SWITCH, False) is (label == 'D'), 'incorrect direct switch')
        require(props['System.Threading.ThreadPool.UnfairSemaphoreSpinLimit'] == 0, 'spin limit')
        configs.append(config)
        hashes[label+'Config'] = sha(cfg)
        hashes[label] = sha(folder/'UsbSharp.dll')
    require(all(cfg == configs[0] for cfg in configs), 'host mismatch')
    require(hashes['Q'] == hashes['D'] and hashes.get('A') != hashes['D'], 'wrong library')
    if app == 'LinuxPerf' and original:
        require(hashes['LinuxPerf.dll'] == sha(BIN/'LinuxPerf.dll'), 'wrong original caller')
    return hashes


if __name__ == '__main__':
    args = parse_args()
    collect(args, COUNTS[args.mode], ORDER[args.group-1], dict(hashes=binaries()),
            {k: (Path('direct')/k, 'C') for k in 'AQD'})
