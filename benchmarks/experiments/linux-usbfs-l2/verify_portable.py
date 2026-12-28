"""Review the recorded portable API and live alternate-setting checks, without hardware."""
import json
from collections import Counter
from pathlib import Path


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify(file):
    identity, *rows = map(json.loads, file.read_bytes().splitlines())
    # Exact binaries used for this capture. A new build needs a separate record.
    require(identity == {
        'windows': 'b0a7da2c4184e19b33d1704fac8f9ed56e96745221563eadba61a0192737595d',
        'linux': '09119abafec3f5a109b76ef7fe7a1fbc7867ae14c5aa849aaa5c1141213ff5b8',
    }, 'Wrong contract binaries')
    boards = [(n, 'usbfs') for n in range(1, 9)]
    for n in range(1, 9):
        order = ('events', 'IOCP') if n % 2 else ('IOCP', 'events')
        boards.extend((n, mode) for mode in order)
    require([(r['block'], r['mode']) for r in rows[:24]] == boards, 'Unexpected board run order')
    require([(r['boot'], r['mode']) for r in rows[24:]] == [(n, 'gadget') for n in range(1, 9)],
            'Missing or reordered guest boot')
    firmware = {}
    for row in rows[:24]:
        mode, lines = row['mode'], row['output']
        windows = mode != 'usbfs'
        product = '6877' if windows else '6632'
        model = 'AUS' if windows else 'AUD'
        expected = ['GET_DESCRIPTOR 18 B, iProduct descriptor=2 control=2']
        if windows:
            expected = [
                'GET_DESCRIPTOR 18 B, iProduct descriptor=4 control=2',
                'Observed Windows S-board iProduct difference, verifying the control reply independently.',
                'ControlTransfer and ControlReadAsync matched 18 bytes: 1201000200000040B7347768010001020301',
                f'Windows completion: {mode}',
            ]
        require(lines[-3].startswith(f'Firmware {model} '), 'Unexpected board model')
        expected += [firmware.setdefault(model, lines[-3]),
                     'PASS portable depth 4: third canceled with original token, slots 1/2/4 verified',
                     f'PASS portable consumer 34b7:{product} interface=1 setting=0 transfers=32 verified replies']
        require(lines == expected, f'Incomplete board run {mode} {row["block"]}')
    for row in rows[24:]:
        lines = row['output']
        require(lines[:4] == rows[24]['output'][:4] and
                f"{identity['linux']}  app/UsbSharp.Portable.Contract.dll" in lines[:4], 'Guest build mismatch')
        for marker in [
            'GUEST probe effective uid=1000',
            'PASS runtime SET_INTERFACE: 16 switches, 64 reads drained, 16 unaffected reads, 48 new echoes',
            'PASS rejected native SET_INTERFACE invalidated old endpoints, retry confirmed setting 7',
            'PASS USB and eventfd counts returned to baseline',
            'PASS portable consumer f055:1102 interface=0 setting=7 transfers=3 verified replies',
            'PASS UsbSharp usbfs gadget guest',
        ]:
            require(lines.count(marker) == 1, f'Boot {row["boot"]}: missing {marker}')
        selections = [line for line in lines if line.startswith('GADGET selected ')]
        settings = [0, 7, 0, 7, 0] + [7, 0] * 8 + [7, 0, 7, 0]
        require(selections == [f'GADGET selected alt={n} packet={32 if n else 16}' for n in settings],
                'Missing or unexpected setting transition')
        live = lines[lines.index('PASS alt=0 silent interrupt drain') + 1:]
        for i in range(16):
            setting, size = (7, 32) if i % 2 == 0 else (0, 16)
            require(live[2*i:2*i+2] == [f'GADGET selected alt={setting} packet={size}',
                                         f'GADGET echoed 3 packets on alt={setting}'], 'Device echo sequence')
        require(lines[-1].endswith('reboot: Power down'), 'Unclean guest exit')
    counts = Counter(row['mode'] for row in rows)
    print('Accepted processes:', dict(counts))
    print('Verified hardware replies:', len(boards) * (32 + 3))
    print('Runtime switches, drained reads, surviving reads, new echoes:',
          *(counts['gadget'] * n for n in (16, 64, 16, 48)))


if __name__ == '__main__':
    verify(Path(__file__).with_name('portable.jsonl'))
