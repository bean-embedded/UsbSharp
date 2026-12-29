"""Archive and strace parsing regressions, including python -O."""
import contextlib
import io
import unittest

from queue_report import diagnostics, hot, load
from queue_trace import count_calls


class QueueTests(unittest.TestCase):
    def test_invalid_window(self):
        for change in ('hash', 'cancel', 'order', 'settings', 'count'):
            data = load('queue.jsonl')
            g = next(x for x in data if x['mode'] == 'can')
            row = g['results'][0]
            if change == 'hash':
                for group in data:
                    group['hashes']['C'] = 'unexpected'
            elif change == 'cancel':
                row['drain']['canceled'] = 3
            elif change == 'order':
                g['results'].reverse()
            elif change == 'settings':
                g['final']['enabled'][1] = 1
            else:
                row['after']['rx'][4] -= 1
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                hot(data)

    def test_incomplete_drain(self):
        cancel = load('queue-cancel.jsonl')
        cancel[0]['ns'].pop()
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(RuntimeError):
            diagnostics(load('queue-trace.jsonl'), cancel)

    def test_interleaved_trace(self):
        counts = count_calls([
            '11 ioctl(34, USBDEVFS_SUBMITURB <unfinished ...>',
            '12 write(32<anon_inode:[eventfd]>, "1", 8) = 8',
            '11 <... ioctl resumed>, 0xabcd) = 0',
            '11 ioctl(34, USBDEVFS_SUBMITURB, 0xabcd) = 0',
        ])
        self.assertEqual((counts['submit'], counts['wake'], counts['addresses']), (2, 1, 1))


if __name__ == '__main__':
    unittest.main()
