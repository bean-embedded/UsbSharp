"""Independent profile with longer warm-up for the tiered compiler."""
from fixed_study import run, ORDER as ALL_ORDERS

ORDER = ALL_ORDERS[:3]

COUNTS = {'query': (65536,32768), 'can': (56000,42000)}

if __name__ == '__main__':
    run('fixed-cpu', ORDER, COUNTS)
