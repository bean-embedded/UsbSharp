"""Two balanced four-treatment squares. Keep LinuxPerf and all host settings fixed."""
from pathlib import Path
from run import BIN, collect, parse_args, require, sha

ORDER = ('ABDC', 'BCAD', 'CDBA', 'DACB', 'ACDB', 'CBAD', 'BDCA', 'DABC')
COUNTS = {'query': (8192, 24576), 'can': (7000, 28000)}
ROOTS = {label: Path('q')/label for label in 'ABCD'}


def binaries():
    hashes = {}
    for label, folder in ROOTS.items():
        for suffix in ['dll', 'runtimeconfig.json', 'deps.json']:
            name = f'LinuxPerf.{suffix}'
            require(sha(folder/name) == sha(BIN/name), 'caller mismatch')
            hashes[name] = sha(BIN/name)
        hashes[label] = sha(folder/'UsbSharp.dll')
    require(len({hashes[k] for k in ROOTS}) == 4, 'expected four distinct libraries')
    return hashes


if __name__ == '__main__':
    args = parse_args(groups=len(ORDER))
    collect(args, COUNTS[args.mode], ORDER[args.group-1], dict(hashes=binaries()),
            {label: (folder, 'C') for label, folder in ROOTS.items()})
