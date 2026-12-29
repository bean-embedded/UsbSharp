"""Same tests and cancellation barriers as the fixed-consumer study."""
import os
from board import locate, require
from fixed_diagnostics import drain
from receipt_study import ORDER


if __name__ == '__main__':
    require(os.geteuid() != 0, 'run unprivileged')
    drain(*locate(), root='receipt-drain', orders=ORDER, labels='CR')
