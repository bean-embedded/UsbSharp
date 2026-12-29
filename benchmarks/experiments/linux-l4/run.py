"""Collect one three-process block. Keep the board supervisor outside process CPU."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
from board import Board, locate, require

BIN = Path('bin/Release/net11.0')
ORDER = ('ABC', 'BCA', 'CAB', 'CBA', 'ACB', 'BAC')
COUNTS = {'query': (8192, 24576), 'can': (7000, 28000)}


def invoke(path, backend, mode, bus, addr, counts, session):
    cmd = {'A': ['./usbfs'], 'B': ['./libusb'], 'C': ['dotnet', str(path / 'LinuxPerf.dll')]}[backend]
    result = subprocess.run(cmd + [mode] + list(map(str, (bus, addr, *counts, session))),
                            stdout=subprocess.PIPE, text=True, timeout=40, check=True)
    warm, first, hot, drain = map(json.loads, result.stdout.splitlines())
    return dict(warm=warm, first=first, hot=hot, drain=drain)


def deltas(start, end, key):
    return [(b-a) % 2**32 for a, b in zip(start[key], end[key])]


def check(row, counts):
    can = row['mode'] == 'can'
    for key, stop, count in zip(('warm', 'hot'), ('first', 'drain'), counts):
        m, d = row[key], row[stop]
        require(m['count'] == count and m['rx'] >= m['samples'] > 0 and m['wallNs'] > 0 and
                m['cpuNs'] > 0 and m['p99Ns'] > 0 and m['threads'] > 0, 'bad window')
        require(d['pending'] == d['canceled'] == (4 if can else 1) and d['late'] == 0 and
                d['drainNs'] > 0, 'bad cancellation')
        if can:
            require(m['tx'] == (count+6)//7 and m['bytes'] >= 152*count and m['status'] > 0, 'bad CAN count')
        else:
            require(m['rx'] == m['tx'] == m['samples'] == count and not m['status'] and
                    m['bytes'] == 49*count, 'bad query')
    require(row['drain']['idleWallNs'] >= 490000000, 'idle interval')
    if can:
        start, end = row['before'], row['after']
        n = sum(counts)
        require(start['enabled'] == end['enabled'] == [1, 1] and
                deltas(start, end, 'tx') == [n, n, 0, 0, 0, 0] and
                deltas(start, end, 'rx') == [0, 0, 0, 0, n, 0], f'board mismatch {start} {end}')


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def collect(args, counts, order, journal, callers):
    require(os.geteuid() != 0, 'run unprivileged')
    can = args.mode == 'can'
    require(not can or args.isolated_can0_to_can1, 'CAN0 and CAN1 must be wired only to each other')
    bus, addr = locate()
    journal.update(mode=args.mode, group=args.group, order=order, results=[])
    def block(board):
        for backend in order:
            start = board.snapshot() if board else None
            if start:
                require(start['enabled'] == [1, 1], 'test link inactive')
            folder, method = callers[backend]
            row = invoke(folder, method, args.mode, bus, addr, counts, start['session'] if start else 0)
            row.update(mode=args.mode, backend=backend, before=start, after=board.snapshot() if board else None)
            print(backend, row['hot'], flush=True)
            check(row, counts)
            journal['results'].append(row)
    with args.out.open('x') as output:
        board = Board(bus, addr) if can else None
        try:
            if board:
                with board.link(journal):
                    block(board)
            else:
                block(None)
        finally:
            if board:
                board.close()
            json.dump(journal, output, separators=(',', ':'))
            output.write('\n')


def parse_args(pilot=False, groups=6):
    parser = argparse.ArgumentParser()
    parser.add_argument('mode', choices=COUNTS)
    parser.add_argument('group', type=int, choices=range(1, groups + 1))
    parser.add_argument('out', type=Path)
    if pilot:
        parser.add_argument('--pilot', action='store_true')
        parser.add_argument('--baseline-sha256', default='3cc7de43a39df13b995042e69c922c4046d3b41edccba812dc7902f15b8a7e1f')
    parser.add_argument('--isolated-can0-to-can1', action='store_true')
    def interrupted(*_):
        raise KeyboardInterrupt()
    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGHUP, interrupted)
    return parser.parse_args()


if __name__ == '__main__':
    args = parse_args(pilot=True)
    counts = COUNTS[args.mode] if not args.pilot else ((700, 3500) if args.mode == 'can' else (1024, 4096))
    hashes = {p.name: sha(p) for p in (Path('usbfs'), Path('libusb'), BIN/'UsbSharp.dll',
                                       BIN/'LinuxPerf.dll', BIN/'LinuxPerf.runtimeconfig.json')}
    require(hashes['UsbSharp.dll'] == args.baseline_sha256.lower(),
            'expected tested preview package')
    collect(args, counts, ORDER[args.group-1], dict(pilot=args.pilot, hashes=hashes),
            {label: (BIN, label) for label in 'ABC'})
