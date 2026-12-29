import contextlib
import io
import unittest

from receipt_report import checked, drains, load, receipt_study, receipt_followup, receipt_profile


class ReceiptTests(unittest.TestCase):
    def test_reject_modified_data(self):
        for change in ['hash', 'mode', 'identity', 'time', 'count', 'duplicate']:
            data = load('receipt-followup.jsonl')
            group = next(g for g in data if g['mode']=='can')
            row = next(r for r in group['results'] if r['backend']=='E')
            if change == 'hash':
                for g in data:
                    g['hashes']['eager'] = g['hashes']['UsbSharp.dll']
            elif change == 'mode':
                row['warm']['mode'] = 'C'
            elif change == 'identity':
                row['hot']['tid'] += 1
            elif change == 'time':
                row['drain']['consumedNs'] = row['drain']['drainNs']-1
            elif change == 'count':
                row['after']['rx'][4] += 1
            else:
                data.append(group)
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                checked(data, receipt_followup)

    def test_missing_or_migrated(self):
        with self.assertRaises(RuntimeError):
            checked(load('receipt.jsonl')[:-1], receipt_study)
        data = load('receipt-profile.jsonl')
        for thread in data[0]['results'][0]['hot']['profile']['rows']:
            if thread['caller']:
                thread['tid'] += 1
        with self.assertRaises(RuntimeError):
            checked(data, receipt_profile)

    def test_incomplete_drain(self):
        data = load('receipt-final-cancel.jsonl')
        data[-1]['consumed'].pop()
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(RuntimeError):
            drains(data, True)


if __name__ == '__main__':
    unittest.main()
