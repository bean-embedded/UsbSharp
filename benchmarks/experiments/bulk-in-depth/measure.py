"""在已编译的实验检出中串行测量三种实现，保留同一进程的预热与正式数据。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from datetime import datetime, timezone

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('experiment', type=Path, help='已编译的实验检出目录')
parser.add_argument('output', type=Path, help='新建的 JSONL 记录文件')
parser.add_argument('--reverse', action='store_true', help='颠倒深度顺序，测量第 4～6 组')
args = parser.parse_args()
experiment = args.experiment.resolve()
first_block = 3 if args.reverse else 0
app = experiment / 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
native = experiment / 'artifacts/libusb-c/usb2canfd-libusb-c.exe'
patch = Path(__file__).with_name('depth.patch')

def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def require(condition, message):
    if not condition:
        raise ValueError(message)

def emit(file, **fields):
    file.write(json.dumps(fields, ensure_ascii=False, separators=(',', ':')) + '\n')
    file.flush()

modes = ['usbsharp', 'usbsharp-events', 'libusb-c']
reference = None
with args.output.open('x', encoding='utf8') as file:
    emit(file, Event='Start', UTC=datetime.now(timezone.utc).isoformat(), PatchSha256=sha256(patch),
         Identity=json.loads(subprocess.check_output(['dotnet', app, '--identity'])),
         AppSha256=sha256(app), BenchmarkSha256=sha256(app.with_name('UsbSharp.Benchmarks.dll')),
         NativeSha256=sha256(native), LibusbSha256=sha256(native.with_name('libusb-1.0.dll')))
    for block in range(first_block, first_block + 3):
        rotation = block % 3
        for index, mode in enumerate(modes[rotation:] + modes[:rotation]):
            for depth in ((1, 4) if (block + index) % 2 == 0 else (4, 1)):
                managed = mode != 'libusb-c'
                command = ['dotnet', app, mode, '5'] if managed else [native, '5', '14', 'raw-off']
                run = subprocess.run(command, capture_output=True, encoding='utf8',
                                     env={**os.environ, 'USBSHARP_READ_DEPTH': str(depth), 'USBSHARP_EXPERIMENT_WINDOW': '14'})
                if run.returncode:
                    raise RuntimeError(f'{mode}, depth={depth}\n{run.stdout}\n{run.stderr}')
                lines = run.stdout.splitlines()
                data = [json.loads(line) for line in lines if line.startswith('{')]
                restored = [line for line in lines if '原位定时及模式已读回' in line or 'restored and read back' in line]
                require(len(data) == len(restored) == 2, f'缺少测量结果或配置恢复确认：{run.stdout}')
                for phase, result, restore in zip(('Warmup', 'Measured'), data, restored):
                    board = result['Board']
                    require(board['Admitted'] == board['Completed'] == board['Received'] == result['TxConfirmed'] == result['RxVerified'] > 0,
                            f'主机和板卡帧数不一致：{result}')
                    require(board['Failed'] == board['TxDropped'] == board['RxDropped'] == result['Duplicates'] == result['Missing'] == 0,
                            f'发现错误、重复或丢帧：{result}')
                    require(result['Window'] == 14 and result['RxDepth'] == depth and not result['RawIo'], f'负载参数有误：{result}')
                    require(result['Seconds'] == (2 if phase == 'Warmup' else 5), f'测量时长有误：{result}')
                    if managed:
                        require(result['TailBytes'] == 0 and result['RxBlockBytes'] == 4096 and result['MaxTxBatchFrames'] == 7,
                                f'读取块、组包上限或尾帧有误：{result}')
                        load = result['Workload']
                        workload = [load['Firmware'].split(' (')[0], load['ChannelTiming'], load['CanClockHz']]
                    else:
                        n = 0 if phase == 'Warmup' else 1
                        version = [x.split(',')[0] for x in lines if x.startswith('AUS ')][n]
                        setup = [x for x in lines if x.startswith('CAN0 original=')][n]
                        timing, clock = re.search(r'workload=(\w+) clock=(\d+)', setup).groups()
                        workload = [version, timing, int(clock)]
                    if reference is None:
                        reference = workload
                    require(workload == reference, f'{mode} 的工作负载不一致：{workload} / {reference}')
                    emit(file, Event='Run', Block=block+1, Mode=mode, Phase=phase, Workload=workload, Result=result, Restored=restore)
                print(f'{block+1}/6 {mode} depth={depth}: {data[-1]["RxVerified"]} frames', flush=True)
    emit(file, Event='Completed')
