import copy
import json
import unittest

import report
import run


class Tests(unittest.TestCase):
    def setUp(self):
        self.rows = list(map(json.loads, (report.ROOT/'baseline.jsonl').read_text(encoding='utf8').splitlines()))
        self.can = next(row for row in self.rows if row['mode'] == 'can')

    def test_reject(self):
        for target, key, value in [
            (self.can, 'restored', False),
            (self.can['hashes'], 'UsbSharp.dll', 'different'),
            (self.can['results'][0]['after'], 'rx', [0]*6),
            (self.can['results'][1]['hot'], 'tx', 1),
            (self.can['results'][2]['drain'], 'canceled', 3),
        ]:
            with self.subTest(key=key):
                saved, target[key] = target[key], value
                with self.assertRaises(RuntimeError):
                    report.verify(self.rows, run)
                target[key] = saved

    def test_incomplete(self):
        for data in [self.rows[:-1], self.rows+[copy.deepcopy(self.can)]]:
            with self.assertRaises(RuntimeError):
                report.verify(data, run)

    def test_rollover(self):
        self.assertEqual(run.deltas(dict(tx=[2**32-1]), dict(tx=[2]), 'tx'), [3])


if __name__ == '__main__':
    unittest.main()
