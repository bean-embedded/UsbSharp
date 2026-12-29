import contextlib
import io
import unittest

import direct_report as report


class DirectTests(unittest.TestCase):
    def test_switch_or_library_mismatch(self):
        for key in ('DConfig', 'Q'):
            records = report.load('direct.jsonl')
            for entry in records:
                entry['hashes'][key] = 'wrong'
            with self.assertRaises(RuntimeError):
                report.windows(records)

    def test_thread_checks(self):
        for error in ('double', 'missing', 'unbalanced', 'caller'):
            hot = report.load('direct-profile.jsonl')[0]['results'][0]['hot']
            threads = hot['profile']['rows']
            if error == 'double':
                threads.append(threads[0])
            elif error == 'missing':
                hot['profile']['exited'].append(1)
            elif error == 'unbalanced':
                hot['cpuNs'] *= 2
            else:
                for t in threads:
                    t['caller'] = False
            with self.subTest(error=error), self.assertRaises(RuntimeError):
                report.breakdown(hot)

    def test_cancellation_count(self):
        cancel = report.load('direct-cancel.jsonl')
        cancel[0]['ns'].pop()
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(RuntimeError):
            report.diagnostics(report.load('direct-trace.jsonl'), cancel)


if __name__ == '__main__':
    unittest.main()
