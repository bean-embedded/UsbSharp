"""Check the 8 paired native-D runs using only the saved per-process outputs."""
import json
from pathlib import Path
from collections import Counter


def check(condition, detail):
    if not condition:
        raise ValueError(detail)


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
    print(version)
    print('Rounds:', dict(counts))
    print('Depth-four replies:', (counts['keep'] + counts['board-l2-depth4']) * 4 +
          (counts['cancel'] + counts['board-l2-cancel']) * 3)


if __name__ == '__main__':
    main()
