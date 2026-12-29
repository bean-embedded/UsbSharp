"""Change only UsbSharp.dll. Compile control and candidate from the same path."""
from pathlib import Path
from run import BIN, collect, parse_args, require, sha

COUNTS = {'can': (3500, 14000), 'query': (4096, 16384)}
ORDER = ('XY', 'YX', 'YX', 'XY', 'XY', 'YX')


if __name__ == '__main__':
    args = parse_args()
    roots = {'X': Path('control'), 'Y': Path('candidate')}
    hashes = {}
    for label, folder in roots.items():
        for suffix in ['dll', 'runtimeconfig.json', 'deps.json']:
            file = f'LinuxPerf.{suffix}'
            require(sha(folder/file) == sha(BIN/file), 'caller must match baseline')
            hashes[file] = sha(BIN/file)
        hashes[label] = sha(folder/'UsbSharp.dll')
    require(hashes['X'] != hashes['Y'], 'compared the same library')
    collect(args, COUNTS[args.mode], ORDER[args.group-1], dict(hashes=hashes),
            {label: (folder, 'C') for label, folder in roots.items()})
