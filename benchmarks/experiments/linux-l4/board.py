"""Control plane for one isolated, externally wired dual-channel D. No data traffic here."""
from contextlib import contextmanager
import ctypes as c
from pathlib import Path
import secrets
import struct
import time


def require(condition, msg):
    if not condition:
        raise RuntimeError(msg)


def locate():
    matches = []
    for path in Path('/sys/bus/usb/devices').glob('*'):
        if (path / 'idVendor').exists() and (path / 'idVendor').read_text().strip() == '34b7' and \
                (path / 'idProduct').read_text().strip() == '6632':
            matches.append((int((path / 'busnum').read_text()), int((path / 'devnum').read_text())))
    require(len(matches) == 1, 'Expected exactly one 34b7:6632')
    return matches[0]


def crc(payload):
    value = 0
    for b in payload:
        value ^= b
        for _ in range(8):
            value = (value >> 1) ^ (0xa001 if value & 1 else 0)
    return struct.pack('<H', value)


class Board:
    def __init__(self, bus, node):
        self.usb = c.CDLL('libusb-1.0.so.0')
        self.usb.libusb_open_device_with_vid_pid.restype = c.c_void_p
        require(not self.usb.libusb_init(None), 'init')
        self.dev = c.c_void_p(self.usb.libusb_open_device_with_vid_pid(None, 0x34b7, 0x6632))
        require(self.dev, 'open')
        self.usb.libusb_get_device.restype = c.c_void_p
        d = c.c_void_p(self.usb.libusb_get_device(self.dev))
        require((self.usb.libusb_get_bus_number(d), self.usb.libusb_get_device_address(d)) == (bus, node), 'device moved')
        require(not self.usb.libusb_claim_interface(self.dev, 1), 'command interface busy')
        # Refuse a busy data interface before changing either CAN channel.
        require(not self.usb.libusb_claim_interface(self.dev, 2), 'data interface busy')
        require(not self.usb.libusb_release_interface(self.dev, 2), 'data release')

    def close(self):
        self.usb.libusb_close(self.dev)
        self.usb.libusb_exit(None)

    def transfer(self, endpoint, payload=None):
        buf = c.create_string_buffer(512) if payload is None else payload
        n = c.c_int()
        rc = self.usb.libusb_bulk_transfer(self.dev, endpoint, buf, len(buf), c.byref(n), 4000)
        require(not rc, f'EP {endpoint:x} error {rc}')
        return bytes(buf[:n.value])

    def cmd(self, op, data=b''):
        message = struct.pack('<BH', op, len(data)) + data
        request = b'\xa5' + message + crc(message) + b'\x5a'
        require(self.transfer(2, request) == request, 'short command')
        r = self.transfer(0x82)
        require(len(r) >= 8 and r[:3] == bytes([0xa5, op, 0]) and r[-1] == 0x5a and
                struct.unpack_from('<H', r, 3)[0] == len(r) - 8 and crc(r[1:-3]) == r[-3:-1], f'bad reply {op}')
        return r[5:-3]

    def settings(self):
        raw = [self.cmd(13, bytes([i])) for i in range(2)]
        require(all(len(s) == 25 for s in raw), 'timing length')
        return [s[:22] for s in raw]

    def idle(self):
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline:
            if all(self.cmd(27, bytes([i]))[4] == 0 for i in range(2)):
                return
            time.sleep(.01)
        raise RuntimeError('CAN still busy')

    def snapshot(self):
        self.idle()
        require(not self.usb.libusb_claim_interface(self.dev, 0), 'status busy')
        try:
            nonce = secrets.randbelow(0xfffffffe) + 1
            request = struct.pack('<IB', nonce, 0)
            sync = self.cmd(26, request)
            require(len(sync) == 18 and sync[:4] == request[:4] and sync[8:10] == b'\2\0' and
                    sync[12:16] == bytes(4) and struct.unpack_from('<H', sync, 16)[0] >= 14, 'bad credit sync')
            deadline = time.monotonic() + 6
            while time.monotonic() < deadline:
                data = self.transfer(0x83)
                if not data or data[6:10] != request[:4]:
                    continue
                require(data[:3] == b'DC\2' and struct.unpack_from('<H', data, 4)[0] == len(data), 'status header')
                offset, counters, enabled = 14, {}, {}
                for _ in range(data[3]):
                    kind, channel, size = struct.unpack_from('<BBH', data, offset)
                    offset += 4
                    if kind == 2 and channel in (0, 1):
                        require(size == 30, 'stats size')
                        counters[channel] = list(struct.unpack_from('<6I', data, offset))
                        enabled[channel] = data[offset+28]
                    offset += size
                require(offset == len(data), 'status length')
                if len(counters) == 2:
                    return dict(session=nonce, enabled=[enabled[0], enabled[1]], tx=counters[0], rx=counters[1])
            raise TimeoutError('No matching periodic report')
        finally:
            require(not self.usb.libusb_release_interface(self.dev, 0), 'status release')

    def enable(self, channel, value):
        require(self.cmd(0 if value else 1, bytes([channel])) == bytes([1, value]), 'enable readback')

    def configure(self, settings):
        for channel, value in enumerate(settings):
            require(self.cmd(5, bytes([channel]) + value) == b'', 'timing ACK')
        time.sleep(1.35)
        require(self.settings() == settings, 'timing readback')

    @contextmanager
    def link(self, journal):
        require(self.cmd(6)[:6] == b'AUD\2\0\1', 'firmware')
        module = self.cmd(22)
        require(len(module) == 71 and module[0] == 2 and struct.unpack_from('<I', module, 3)[0] == 80000000, 'module')
        watchdog = self.cmd(23)
        require(len(watchdog) == 5 and watchdog[0] == 0, 'expected disabled watchdog')
        before = self.settings()
        require(before == [bytes.fromhex('0a02001d000a0002000200050002000200e803000000')]*2, 'unexpected original settings')
        initial = self.snapshot()
        require(initial['enabled'] == [0, 0], 'both channels must start disabled')
        test = [bytes.fromhex('0b02001d000a00020001000c0003000300e803000000')]*2
        journal.update(initial=initial, original=[v.hex() for v in before], test=test[0].hex(), watchdog=watchdog.hex())
        try:
            self.configure(test)
            self.enable(1, 1)
            self.enable(0, 1)
            time.sleep(.15)
            yield
        finally:
            errors = []
            for action in (lambda: self.enable(0, 0), lambda: self.enable(1, 0), self.idle,
                           lambda: self.configure(before)):
                try:
                    action()
                except Exception as e:
                    errors.append(str(e))
            final = self.snapshot()
            require(not errors and final['enabled'] == [0, 0] and self.settings() == before and
                    self.cmd(23) == watchdog, f'restore failed {errors}')
            journal.update(final=final, restored=True)
            print('RESTORED', journal['original'], final['enabled'], flush=True)
