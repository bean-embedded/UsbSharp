from fixed_profile import COUNTS
from receipt_study import ORDER as ALL, run

ORDER = ALL[:4]
if __name__ == '__main__':
    run('profile', ORDER, COUNTS, prefix='deferred-')
