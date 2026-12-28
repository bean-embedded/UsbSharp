"""Check native D-board records and the independently recorded USB gadget boots."""
import json
from pathlib import Path
from collections import Counter


def check(condition, detail):
    if not condition:
        raise ValueError(detail)


def check_physical(head, version):
    record = json.loads(Path(__file__).with_name('physical-d.json').read_bytes())
    check(all(record[key] == value for key, value in head.items()), 'Different build, board, or environment')
    old, new = record['node'], record['nodeAfter']
    events = [line.split('] ', 1)[1] for line in record['kernelEvents']]
    check(old != new and len(events) == 4, 'Expected device re-enumeration')
    check(events[0] == f'usb 1-8: USB disconnect, device number {int(Path(old).name)}', 'Missing disconnect')
    check(events[1].startswith(f'usb 1-8: new high-speed USB device number {int(Path(new).name)} ') and
          'idVendor=34b7, idProduct=6632' in events[2] and events[3].endswith('DM-USB2CANFD-D'), 'Wrong device')
    control = 'PASS async Control IN: requested 64 B, matched 18 B device descriptor'
    lines = record['unplug']
    check(lines[:3] == [f'Board 34b7:6632 on {old}', control, 'READY 4 pending URBs; disconnect device now'],
          'Four reads were not pending')
    check(lines[-1] == 'PASS detach with four in-flight reads and bounded close', 'Close failed')
    # These are the observed statuses in submission order for this recording only.
    check(lines[3:-1] == [f'disconnect completion errno={n}' for n in [71, 108, 108, 108]], 'Missing or changed terminal status')
    claim = [f'{new} topology=1-8 34b7:6632 active=1 interfaces=0,1,2,3,4', 'PASS claim/release bInterfaceNumber=1']
    managed = [f'Board 34b7:6632 on {new}', control, version]
    native = [f'slot {n} response 42 B (CRC verified)' for n in range(4)]
    expected = (claim + native + managed + ['PASS 32 rounds of depth-four Bulk: 128 verified short replies',
                'third request reaped status=-2'] + [native[i] for i in (0, 1, 3)] + managed +
                ['PASS 32 rounds: third Bulk IN canceled with original token; 96 verified short replies on the other slots'] +
                managed + ["PASS silent Bulk IN reports the request's deadline after reap",
                           'PASS silent close drained all four URBs and allowed reopen and claim'] + claim)
    check(record['reopen'] == expected, 'Incomplete re-open verification')
    print('Physical unplug: four terminal results, bounded close, re-open and depth-four checks passed')


def check_gadget():
    records = [json.loads(row) for row in Path(__file__).with_name('gadget.jsonl').read_bytes().splitlines()]
    check([r['boot'] for r in records] == list(range(1, 9)), 'Incomplete gadget boots')
    reference = records[0]['log'][:3]
    for name, line in zip(['app/UsbSharp.Linux.Tests.dll', 'app/UsbSharp.Linux.dll', 'bin/interrupt-gadget'], reference, strict=True):
        digest, path = line.split()
        check(name == path and len(bytes.fromhex(digest)) == 32, 'Invalid binary identity')
    echoes = 0
    for row in records:
        log = row['log']
        check(log[:3] == reference, 'Guest binaries changed')
        check('GUEST probe effective uid=1000' in log and 'GUEST kernel 6.8.0-40-generic' in log, 'Guest environment')
        check([x for x in log if x.startswith('GADGET selected')] == [
            f'GADGET selected alt={a} packet={n}' for a, n in [(0, 16), (7, 32), (0, 16), (7, 32), (0, 16)]
        ], 'Unexpected alternate settings')
        for alt in [7, 0]:
            for size in [3, 65]:
                check(log.count(f'GADGET echoed {size} packets on alt={alt}') == 1, 'Peripheral count')
                echoes += size
            for result in ['descriptor, invalid setting and stale snapshot checks',
                           'interrupt cancellation, deadline and setup guard',
                           'cancel third, ordered interrupt reads 1/2/4',
                           '65 interrupt OUT/IN echoes including zero, short and full packets after EP0 stall',
                           'silent interrupt drain']:
                check(log.count(f'PASS alt={alt} {result}') == 1, f'boot {row["boot"]}: {result}')
        check(log[-4:-1] == ['PASS USB and eventfd counts returned to baseline',
                            'PASS gadget-l2', 'PASS UsbSharp usbfs gadget guest'] and
              log[-1].endswith('reboot: Power down'), 'Incomplete guest exit')
    print('Cold boots:', len(records), 'verified interrupt OUT/IN pairs:', echoes)


def main():
    file = Path(__file__).with_name('native-d.jsonl')
    head, *rows = map(json.loads, file.read_bytes().splitlines())
    check(head['pid'] == '6632' and head['uid'] != 0, 'Expected the D board under a normal user')
    order = ['keep', 'board-l2-depth4', 'cancel', 'board-l2-cancel', 'board-l2']
    reverse = [order[1], order[0], order[3], order[2], order[4]]
    expected = [(n, m) for n in range(1, 9) for m in (order if n % 2 else reverse)]
    check([(r['block'], r['mode']) for r in rows] == expected, 'Missing, duplicated or reordered window')
    counts = Counter()
    version = None
    for row in rows:
        mode = row['mode']
        native = mode in ('keep', 'cancel')
        check(len(row['outputs']) == row['repeats'] == (32 if native else 1), mode)
        for lines in row['outputs']:
            if native:
                wanted = ['third request reaped status=-2'] if mode == 'cancel' else []
                slots = [0, 1, 3] if mode == 'cancel' else [0, 1, 2, 3]
                wanted.extend(f'slot {slot} response 42 B (CRC verified)' for slot in slots)
                check(lines == wanted, (row['block'], mode, lines))
                counts[mode] += 1
                continue
            check(lines[0] == f"Board 34b7:6632 on {head['node']}", 'Wrong node')
            check(lines[1] == 'PASS async Control IN: requested 64 B, matched 18 B device descriptor', 'Control')
            version = version or lines[2]
            check(lines[2] == version and version.startswith('PASS depth-one Bulk IN/OUT: 42 B AUD 2.0.1 '), 'Firmware')
            wanted = {
                'board-l2-depth4': ['PASS 32 rounds of depth-four Bulk: 128 verified short replies'],
                'board-l2-cancel': ['PASS 32 rounds: third Bulk IN canceled with original token; 96 verified short replies on the other slots'],
                'board-l2': ["PASS silent Bulk IN reports the request's deadline after reap",
                             'PASS silent close drained all four URBs and allowed reopen and claim'],
            }
            check(lines[3:] == wanted[mode], (row['block'], mode, lines))
            counts[mode] += 1 if mode == 'board-l2' else 32
    check_gadget()
    check_physical(head, version)
    print(version)
    print('Rounds:', dict(counts))
    print('Depth-four replies:', (counts['keep'] + counts['board-l2-depth4']) * 4 +
          (counts['cancel'] + counts['board-l2-cancel']) * 3)


if __name__ == '__main__':
    main()
