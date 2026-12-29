import contextlib
import io
import unittest

from fixed_report import load, checked, extra


class FixedTests(unittest.TestCase):
    def test_reject_modified(self):
        for failure in ('hash', 'mode', 'tid', 'lost', 'mixed'):
            data = load('fixed.jsonl')
            group = next(g for g in data if g['mode'] == 'can')
            row = next(r for r in group['results'] if r['backend'] == 'C')
            if failure == 'hash':
                for g in data:
                    g['hashes']['CConfig'] = g['hashes']['BConfig']
            elif failure == 'mode':
                row['hot']['mode'] = 'B'
            elif failure == 'tid':
                row['hot']['tid'] += 1
            elif failure == 'lost':
                row['after']['rx'][4] -= 1
            else:
                row['warm']['profile'] = {}
            with self.subTest(failure=failure), self.assertRaises(RuntimeError):
                checked(data)

    def test_migration(self):
        data = load('fixed-profile.jsonl')
        row = next(r for r in data[0]['results'] if r['backend'] == 'B')
        for thread in row['hot']['profile']['rows']:
            if thread['caller']:
                thread['tid'] += 1
        with self.assertRaises(RuntimeError):
            checked(data, True)

    def test_incomplete(self):
        data = load('fixed-cancel.jsonl')
        data[0]['ns'].pop()
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(RuntimeError):
            extra(load('fixed-trace.jsonl'), data)


if __name__ == '__main__':
    unittest.main()
