"""Capture four balanced #67 / #76 WPR pairs; one ETL per process."""
import argparse
from datetime import datetime, timezone
import json
from pathlib import Path
import subprocess
import sys
import uuid

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / 'session-task-delivery'))
from compare import APP, KEY, RECEIPT, run, snapshot
from study import digest

ORDERS = ('AB', 'BA', 'BA', 'AB')
PROFILE = HERE.parent / 'windows.wprp'


def collect(directory):
    directory.mkdir(parents=True, exist_ok=False)
    cfg = json.loads(APP.with_suffix('.runtimeconfig.json').read_bytes())
    cfg['runtimeOptions']['configProperties'][KEY] = 0
    config = directory / 'zero.runtimeconfig.json'
    config.write_text(json.dumps(cfg), encoding='utf-8')
    header = dict(utc=datetime.now(timezone.utc).isoformat(), orders=ORDERS, delivery=RECEIPT,
                  config=cfg, sha256=snapshot(), profile=digest(PROFILE))
    with (directory / 'diagnostic.jsonl').open('x', encoding='utf-8') as log:
        print(json.dumps(header), file=log, flush=True)
        for block, order in enumerate(ORDERS, 1):
            for arm in order:
                mode = 'direct' if arm == 'A' else 'receipt'
                etl = directory / f'{block}-{mode}.etl'
                instance = 'UsbSharp-' + uuid.uuid4().hex
                subprocess.run(['wpr', '-start', str(PROFILE)+'!UsbWindows', '-filemode', '-instancename', instance], check=True)
                try:
                    rows = list(run(arm, config, block, header))
                finally:
                    try:
                        subprocess.run(['wpr', '-stop', etl, '-skipPdbGen', '-instancename', instance], check=True)
                    except BaseException:
                        subprocess.run(['wpr', '-cancel', '-instancename', instance]); raise
                for row in rows:
                    print(json.dumps(dict(row, mode=mode, etl=etl.name, scheduler=False), ensure_ascii=False), file=log, flush=True)
                print(etl.name, rows[1]['result']['WindowTransfers'], flush=True)
        if snapshot() != header['sha256']:
            raise ValueError('Measured binaries changed')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    collect(args.directory)
