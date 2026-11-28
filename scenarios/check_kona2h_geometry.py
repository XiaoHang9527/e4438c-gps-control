from math import dist, sqrt
from struct import unpack_from

from rev_b_geometry import C, OUTPUT_DIR, ecef, elevation, nav_word, read_native, rec, sat, source_ephemerides


def inverse(matrix):
    n = len(matrix)
    a = [row[:] + [float(j == i) for j in range(n)] for i, row in enumerate(matrix)]
    for col in range(n):
        row = max(range(col, n), key=lambda i: abs(a[i][col]))
        a[col], a[row] = a[row], a[col]
        pivot = a[col][col]
        if abs(pivot) < 1e-10:
            raise ValueError('Insufficient satellite geometry')
        a[col] = [x / pivot for x in a[col]]
        for i in range(n):
            if i != col:
                scale = a[i][col]
                a[i] = [x - scale * y for x, y in zip(a[i], a[col])]
    return [r[n:] for r in a]


lat, lon = 19.818888, -155.988055
receiver = ecef(lat, lon, 100)
header, binary = read_native(OUTPUT_DIR / 'KONA2H')
eph = source_ephemerides(binary)
assert len(eph) == 8
max_pdop = 0
min_el = 90
max_next_delay_mismatch = 0
for i in range(12001):
    # Confirm that the actual encoded delay and Doppler agree at each channel's next sample.
    rows = []
    for ch in range(8):
        row = rec(binary, i, ch)
        ticks = row[4] * 45000 + unpack_from('>H', row, 8)[0]
        if i != 12000:
            following = rec(binary, i + 1, ch)
            next_ticks = following[4] * 45000 + unpack_from('>H', following, 8)[0]
            low, high = unpack_from('>Hh', row, 10)
            doppler = (high * 65536 + low) * 45000000 / 2**32
            delta = -doppler * .6 * 45000000 / 1575420000
            max_next_delay_mismatch = max(max_next_delay_mismatch, abs(next_ticks - ticks - delta))
        if i % 50 == 0:
            constellation = eph[row[5]][0]
            tow = 90000 + i * .6
            min_el = min(min_el, elevation(constellation, tow, receiver, lat, lon))
            orbit, _ = sat(constellation, tow - ticks / 45000000)
            length = dist(orbit, receiver)
            rows.append([(orbit[j] - receiver[j]) / length for j in range(3)] + [1.0])
    if rows:
        normal = [[sum(r[j] * r[k] for r in rows) for j in range(4)] for k in range(4)]
        inv = inverse(normal)
        max_pdop = max(max_pdop, sqrt(sum(inv[k][k] for k in range(3))))
print(f'2-hour file min elevation={min_el:.2f} deg, max PDOP={max_pdop:.2f} at 30s sampling, max delay/Doppler inconsistency={max_next_delay_mismatch:.2f} ticks')
assert min_el > 5 and max_pdop < 5 and max_next_delay_mismatch < 2
