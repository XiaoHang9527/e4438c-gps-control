from statistics import median
from struct import pack, unpack_from
import hashlib

from rev_b_geometry import (
    C, INPUT_DIR, OUTPUT_DIR, decode_frame, ecef, elevation, nav_word, range_at, read_native, rec,
    source_ephemerides,
)


START_TOW = 90000
DURATION_SECONDS = 7200
LAT, LON, ALT = 19.818888, -155.988055, 100
RF_HZ = 1_575_420_000
CLOCK_HZ = 45_000_000
CHANNELS = (27, 8, 25, 4, 13, 23, 2, 28)
PARITY_MASKS = (0x3B1F3480, 0x1D8F9A40, 0x2EC7CD00, 0x1763E680, 0x2BB1F340, 0x0B7A89C0)


def parity_bits(data, prev):
    d29, d30 = prev >> 1 & 1, prev & 1
    seeds = (d29, d30, d29, d30, d30, d29)
    parity = 0
    for mask, seed in zip(PARITY_MASKS, seeds):
        parity = (parity << 1) | (((data & mask).bit_count() + seed) & 1)
    return parity


def encode_word(value, prev, non_information=False):
    data = value << 6
    if non_information:
        data &= ~0xc0
        data |= ((parity_bits(data, prev) >> 1) & 1) << 6
        data |= (parity_bits(data, prev) & 1) << 7
        assert parity_bits(data, prev) & 3 == 0
    parity = parity_bits(data, prev)
    if prev & 1:
        data ^= 0x3fffffc0
    return data | parity


def validate_source_nav(source):
    matches = 0
    mismatches = 0
    for ch in range(8):
        prev = 0
        for i in range(3001):
            word = nav_word(rec(source, i, ch))
            data = word ^ (0x3fffffc0 if prev & 1 else 0)
            expected = encode_word(data >> 6, prev, i % 10 in (1, 9))
            matches += expected == word
            mismatches += expected != word
            prev = word
    assert mismatches <= 3, (matches, mismatches)
    return matches, mismatches


def rate_sample(eph, tow, receiver):
    delta = 0.05
    r1 = range_at(eph, tow - delta, receiver)[1]
    r2 = range_at(eph, tow + delta, receiver)[1]
    rate = (r2 - r1) / (2 * delta)
    doppler = -rate / C * RF_HZ
    return round(doppler / CLOCK_HZ * 2**32)


def check_reconstruction(source, ephemerides, receiver):
    delay_errors = []
    doppler_errors = []
    power_products = []
    code_ratios = []
    for idx in range(0, 2995, 5):
        tow = START_TOW + idx * .6
        for ch in range(8):
            row = rec(source, idx, ch)
            prn = row[5]
            # Exclude brief transitions during which a different PRN's data may appear.
            if not all(rec(source, t, ch)[5] == prn for t in (max(0, idx - 50), min(2999, idx + 50))):
                continue
            eph = ephemerides[prn][0]
            actual_ticks = row[4] * 45000 + unpack_from('>H', row, 8)[0]
            calculated = round(range_at(eph, tow, receiver)[1] / C * CLOCK_HZ)
            doppler_low, doppler_high, code_rate = unpack_from('>Hhh', row, 10)
            raw_doppler = doppler_high * 65536 + doppler_low
            doppler_error = (raw_doppler - rate_sample(eph, tow, receiver)) * CLOCK_HZ / 2**32
            delay_errors.append(abs(calculated - actual_ticks))
            doppler_errors.append(abs(doppler_error))
            power_products.append(actual_ticks * unpack_from('>H', row, 6)[0])
            if abs(code_rate) > 25:
                code_ratios.append(code_rate / raw_doppler)
    p95_delay = sorted(delay_errors)[int(len(delay_errors) * .95)]
    p95_doppler = sorted(doppler_errors)[int(len(doppler_errors) * .95)]
    print('source cross-check', len(delay_errors), 'p95 delay ticks', p95_delay, 'p95 Doppler Hz', round(p95_doppler, 3))
    assert p95_delay <= 17 and p95_doppler <= 1.5, (p95_delay, p95_doppler)
    return median(power_products), median(code_ratios)


def make_nav_frames(tow, frame_index, ephemeris_frames, almanac):
    sf4, sf5 = almanac[frame_index % len(almanac)]
    for subframe, template in enumerate((*ephemeris_frames, sf4, sf5), 1):
        words = template[:]
        subframe_end = (tow + subframe * 6) % 604800
        words[1] = ((subframe_end // 6) << 7) | (words[1] & 0x60) | (subframe << 2)
        previous = 0
        for index, word in enumerate(words):
            previous = encode_word(word, previous, index in (1, 9))
            yield previous


def validate_binary(body, nsteps, ephemerides):
    assert len(body) == nsteps * 144 + 140
    for ch, prn in enumerate(CHANNELS):
        previous = 0
        for t in range(nsteps + 1):
            row = rec(body, t, ch)
            assert row[5] == prn
            word = nav_word(row)
            decoded = word ^ (0x3fffffc0 if previous & 1 else 0)
            assert parity_bits(decoded & 0x3fffffc0, previous) == word & 63, (t, ch)
            if t % 10 == 0:
                assert decoded >> 22 == 0x8b
            if t % 10 == 1:
                week_seconds = (decoded >> 13) * 6
                assert week_seconds == START_TOW + (t // 10 + 1) * 6
            previous = word
        decoded_eph = tuple(decode_frame(body, nsteps - 50 + i, ch) for i in (0, 10, 20))
        template_eph = ephemerides[prn][1]
        for expected, actual in zip(template_eph, decoded_eph):
            assert expected[2:9] == actual[2:9]
            assert expected[9] >> 2 == actual[9] >> 2


def main():
    source_header, source = read_native(INPUT_DIR / 'HAWAII')
    print('reference navigation word round-trip', validate_source_nav(source))
    ephemerides = source_ephemerides(source)
    receiver = ecef(LAT, LON, ALT)
    power_scale, code_scale = check_reconstruction(source, ephemerides, receiver)
    print('fitted scales', power_scale, code_scale)
    print('minimum elevations', {prn: round(min(elevation(ephemerides[prn][0], START_TOW+t, receiver, LAT, LON) for t in range(0, DURATION_SECONDS+1,60)), 2) for prn in CHANNELS})
    almanac = [(decode_frame(source, frame * 50 + 30, 0), decode_frame(source, frame * 50 + 40, 0)) for frame in range(25)]
    assert len({p[1][2] >> 16 for p in almanac}) == 25
    nsteps = DURATION_SECONDS * 5 // 3
    nav = []
    for prn in CHANNELS:
        words = []
        frames = ephemerides[prn][1]
        for idx in range(nsteps // 50 + 1):
            words.extend(make_nav_frames(START_TOW + idx * 30, idx, frames, almanac))
        nav.append(words)
    body = bytearray()
    for ch, prn in enumerate(CHANNELS):
        eph = ephemerides[prn][0]
        for t in (0, nsteps):
            assert elevation(eph, START_TOW + t * .6, receiver, LAT, LON) > 5
    prev_delays = {}
    for t in range(nsteps + 1):
        tow = START_TOW + t * .6
        for ch, prn in enumerate(CHANNELS):
            eph = ephemerides[prn][0]
            word = nav[ch][t]
            ticks = round(range_at(eph, tow, receiver)[1] / C * CLOCK_HZ)
            if prn in prev_delays:
                assert abs(ticks - prev_delays[prn]) < 150
            prev_delays[prn] = ticks
            ms, frac_ticks = divmod(ticks, 45000)
            power = round(power_scale / ticks)
            doppler = rate_sample(eph, tow, receiver)
            doppler_change = rate_sample(eph, tow + .6, receiver) - doppler
            code_rate = round(code_scale * doppler)
            if t == nsteps:
                code_rate = doppler_change = 0
            record = pack('>HHBBHHHhhh', word & 65535, word >> 16, ms, prn, power, frac_ticks,
                          doppler & 65535, doppler >> 16, code_rate, doppler_change)
            body.extend(record[:14] if t == nsteps and ch == 7 else record)
    validate_binary(body, nsteps, ephemerides)
    header = source_header.replace(b'NAME=KONA', b'NAME=KONA2H').replace(b'00:30:00', b'02:00:00') + b'>'
    OUTPUT_DIR.mkdir(exist_ok=True)
    target = OUTPUT_DIR / 'KONA2H'
    result = header + body
    if target.exists():
        if target.read_bytes() != result:
            raise ValueError(f'{target} differs from the regenerated scenario')
    else:
        with target.open('xb') as output:
            output.write(result)
    data = target.read_bytes()
    print('generated', target.name, len(data), 'bytes SHA256', hashlib.sha256(data).hexdigest())
    print('validated', nsteps, 'data frames', nsteps*8+8, 'GPS words; TOW', START_TOW, 'to', START_TOW+DURATION_SECONDS)


if __name__ == '__main__':
    main()
