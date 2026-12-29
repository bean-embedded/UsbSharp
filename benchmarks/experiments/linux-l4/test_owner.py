import copy
import unittest
from owner_report import load, checked, diagnostics
from queue_trace import count_calls


class OwnerTests(unittest.TestCase):
    def test_main_integrity(self):
        for case in ('order','library','mode','native','board','late'):
            data = load('owner.jsonl')
            g = next(v for v in data if v['mode']=='can')
            row = next(r for r in g['results'] if r['backend']=='S')
            if case == 'order':
                g['results'].reverse()
            elif case == 'library':
                for group in data:
                    group['hashes']['usbfs'] = 'changed'
            elif case == 'mode':
                row['hot']['mode'] = 'R'
            elif case == 'native':
                next(r for r in g['results'] if r['backend']=='A')['hot']['alloc']=1
            elif case == 'board':
                row['after']['rx'][4] += 1
            else:
                row['drain']['consumedNs'] = 0
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                checked(data)

    def test_owner_identity(self):
        data = load('owner-profile.jsonl')
        rows = data[0]['results']
        s = next(r for r in rows if r['backend']=='S')
        r = next(r for r in rows if r['backend']=='R')
        owner = next(t for t in r['hot']['profile']['rows'] if t['name']=='UsbSharp usbfs')
        s['hot']['profile']['rows'].append(copy.copy(owner))
        with self.assertRaises(RuntimeError):
            checked(data, True)

    def test_split_syscall(self):
        calls = count_calls([
            '12 ioctl(32, USBDEVFS_SUBMITURB <unfinished ...>',
            '11 poll([{fd=32</dev/bus/usb/001/009>, events=POLLOUT}], 1, -1) = 1',
            '12 <... ioctl resumed>, 0xabcd) = 0',
            '11 ioctl(32, USBDEVFS_REAPURBNDELAY, 0x5678) = 0',
        ], record_owner=True)
        self.assertEqual(calls['tids'],dict(submit=[12],reap=[11],discard=[],usbPoll=[11]))

    def test_bad_trace(self):
        trace = load('owner-trace.jsonl')
        s = next(t for t in trace if t['label']=='S')
        s['tids']['discard'] = [s['consumer']+1]
        with self.assertRaises(RuntimeError):
            diagnostics(trace, load('owner-cancel.jsonl'))


if __name__ == '__main__':
    unittest.main()
