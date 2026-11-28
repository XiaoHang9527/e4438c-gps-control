import argparse
from collections import Counter
from hashlib import sha256
from itertools import combinations
from math import dist, sqrt
from struct import pack, unpack_from

from gps_rinex2 import encode_ephemeris, ephemeris_at, read_rinex
from make_rev_b_2hr import (ALT, CLOCK_HZ, LAT, LON, RF_HZ, START_TOW,
                           make_nav_frames, parity_bits)
from rev_b_geometry import (C, INPUT_DIR, OUTPUT_DIR, decode_frame, ecef, elevation, nav_word,
                            range_at, read_native, rec, sat)


DURATION = 12 * 3600
EPOCHS_PER_FRAME = 50
GPS_WEEK = 1428
POWER_SCALE = 11553414747.0
CODE_SCALE = -0.000191590831769947
RECEIVER = ecef(LAT, LON, ALT)


def pdop(active, tow):
    vectors = []
    for eph in active:
        location, _ = sat(eph, tow - .075)
        distance = dist(location, RECEIVER)
        vectors.append(tuple((x-y)/distance for x,y in zip(location, RECEIVER)) + (1,))
    a = [[sum(v[j]*v[k] for v in vectors) for k in range(4)] + [float(j == k) for k in range(4)]
         for j in range(4)]
    for k in range(4):
        pivot = max(range(k,4), key=lambda j: abs(a[j][k]))
        a[k], a[pivot] = a[pivot], a[k]
        denominator = a[k][k]
        if abs(denominator) < 1e-10:
            return float('inf')
        a[k] = [v/denominator for v in a[k]]
        for j in range(4):
            if j != k:
                ratio = a[j][k]
                a[j] = [x-ratio*y for x,y in zip(a[j], a[k])]
    return sqrt(sum(a[i][4+i] for i in range(3)))


def usable(entries, tow):
    eph = ephemeris_at(entries, tow)
    if eph is None:
        first = entries[1][0]
        # Some PRNs' first record in the daily archive is at 02:00. This
        # historical simulation can use it within its fit interval at 01:00.
        if 0 < first['toc']-tow <= 3600 and abs(first['toe']-tow) <= 3600:
            return first
    return eph


def plan_frames(data, duration=DURATION):
    frames = []
    previous = [None]*8
    for elapsed in range(0, duration + 1, 30):
        tow = START_TOW + elapsed
        elevations = {}
        pool = {}
        for prn, entries in data.items():
            ephemeris = usable(entries, tow)
            if ephemeris is None:
                continue
            low = min(elevation(ephemeris, tow+delta, RECEIVER, LAT, LON) for delta in (0,30))
            if low >= 1:
                elevations[prn] = low
                pool[prn] = ephemeris
        assert len(pool) >= 8, (elapsed, sorted(elevations.items()))
        good = {p for p,angle in elevations.items() if angle >= 5}
        previous_prns = [x['prn'] if x else None for x in previous]
        keep = [p for p in previous_prns if p in good]
        if len(keep) < 8:
            candidates = sorted((good if len(good) >= 8 else pool.keys()) - set(keep))
            new = min(combinations(candidates, 8-len(keep)), key=lambda combination: (
                0.17 * sum(p not in previous_prns for p in combination) +
                0.2 * sum(elevations[p] < 5 for p in combination) +
                pdop([pool[p] for p in (*keep, *combination)], tow+15)))
            active = set(keep) | set(new)
            incoming = iter(sorted(active-set(previous_prns)))
            slot_prns = [p if p in active else next(incoming) for p in previous_prns]
        else:
            slot_prns = previous_prns
        current = [pool[p] for p in slot_prns]
        assert len({e['prn'] for e in current}) == 8
        frames.append(current)
        previous = current
    return frames


def delays_and_rates(eph, tow):
    ranges = [range_at(eph, tow+0.6*i, RECEIVER)[1] for i in range(-1, EPOCHS_PER_FRAME+2)]
    doppler = [round(-(ranges[i+2]-ranges[i]) / 1.2 / C * RF_HZ / CLOCK_HZ * 2**32)
               for i in range(EPOCHS_PER_FRAME+1)]
    return [(round(r / C * CLOCK_HZ), doppler[i], doppler[i+1]-doppler[i])
            for i,r in enumerate(ranges[1:EPOCHS_PER_FRAME+1])]


def write_body(plan, pages):
    payload = bytearray()
    previous = None
    for index, active in enumerate(plan):
        tow = START_TOW + index*30
        by_slot = []
        for ch,eph in enumerate(active):
            message = list(make_nav_frames(tow, index, encode_ephemeris(eph), pages))
            samples = delays_and_rates(eph, tow)
            if previous and previous[ch]['prn'] == eph['prn'] and previous[ch] is not eph:
                old_samples = delays_and_rates(previous[ch], tow)
                # Maintain the old geometry until the receiver has all three
                # subframes for the new issue of data.
                samples[:30] = old_samples[:30]
            by_slot.append((eph['prn'], message, samples))
        ending = index == len(plan)-1
        for epoch in range(1 if ending else EPOCHS_PER_FRAME):
            for ch,(prn, message, samples) in enumerate(by_slot):
                word = message[epoch]
                ticks, doppler, change = samples[epoch]
                milliseconds, fraction = divmod(ticks, 45000)
                amplitude = round(POWER_SCALE / ticks)
                code_rate = round(CODE_SCALE*doppler)
                if ending:
                    code_rate = change = 0
                row = pack('>HHBBHHHhhh', word & 65535, word >> 16, milliseconds, prn,
                           amplitude, fraction, doppler & 65535, doppler >> 16, code_rate, change)
                payload.extend(row[:14] if ending and ch == 7 else row)
        previous = active
    return payload


def verify(body, plan, duration=DURATION):
    epoch_count = duration * 5 // 3
    assert len(body) == epoch_count * 144 + 140
    assert len(plan) == duration // 30 + 1
    total_words = 0
    switches = 0
    updates = 0
    max_pdop = 0.0
    max_update_gap = 0.0
    min_in_view = 8
    min_tracking = 8
    prev = [0]*8
    last_ticks = [None]*8
    previous_doppler = [None]*8
    slot_changes = Counter()
    for frame, active in enumerate(plan):
        tow = START_TOW + frame*30
        # Count usable channels while newly assigned satellites are acquiring.
        overhead = 0
        for ch,eph in enumerate(active):
            if frame and eph['prn'] != plan[frame-1][ch]['prn']:
                slot_changes[frame] += 1
                switches += 1
                last_ticks[ch] = previous_doppler[ch] = None
                overhead += 1
            elif frame and eph is not plan[frame-1][ch]:
                updates += 1
            if frame == len(plan)-1:
                continue
            bit_frames = tuple(decode_frame(body, frame*50+k, ch) for k in (0,10,20))
            expected_frames = encode_ephemeris(eph)
            for decoded, expected in zip(bit_frames, expected_frames):
                assert decoded[2:9] == expected[2:9] and decoded[9]>>2 == expected[9]>>2
            assert abs(eph['toe']-tow) <= 7350
        max_pdop = max(max_pdop, pdop(active, tow))
        min_in_view = min(min_in_view, sum(elevation(e, tow, RECEIVER, LAT, LON) >= 5 for e in active))
        if frame:
            min_tracking = min(min_tracking, 8-overhead)
        for epoch in range(1 if frame==len(plan)-1 else EPOCHS_PER_FRAME):
            index = frame * EPOCHS_PER_FRAME + epoch
            for ch,eph in enumerate(active):
                row = rec(body,index,ch)
                assert row[5] == eph['prn']
                word = nav_word(row)
                decoded = word ^ (0x3fffffc0 if prev[ch]&1 else 0)
                assert parity_bits(decoded & 0x3fffffc0, prev[ch]) == word&63
                prev[ch] = word
                if index%10 == 0:
                    assert decoded >> 22 == 0x8b
                if index%10 == 1:
                    assert (decoded>>13)*6 == START_TOW + (index//10+1)*6
                    assert (decoded>>8)&7 == (epoch//10)+1
                frac, low, high = unpack_from('>HHh', row, 8)
                ticks = row[4]*45000 + frac
                assert frac < 45000 and 55 <= row[4] <= 100
                if last_ticks[ch] is not None:
                    dticks = ticks-last_ticks[ch]
                    expected = -previous_doppler[ch] / 2**32 * CLOCK_HZ/RF_HZ * .6 * CLOCK_HZ
                    error = abs(dticks-expected)
                    max_update_gap = max(max_update_gap,error)
                    assert error < 5, (index,ch,error)
                last_ticks[ch] = ticks
                previous_doppler[ch] = high*65536+low
                total_words += 1
    assert total_words == (epoch_count+1)*8
    assert max_pdop < 4.5 and min_in_view >= 6 and min_tracking >= 6, (max_pdop,min_in_view,min_tracking,slot_changes)
    print(f'{total_words} GPS words checked; {switches} channel changes, {updates} ephemeris updates, max simultaneous changes {max(slot_changes.values(),default=0)}')
    print(f'Worst PDOP {max_pdop:.2f}, minimum satellites above 5 deg {min_in_view}, max delay/Doppler inconsistency {max_update_gap:.2f} clock ticks')


def main():
    parser = argparse.ArgumentParser(description='Generate and verify an E4438C KONA REV B scenario.')
    parser.add_argument('--hours', type=int, choices=(12, 24), default=12)
    parser.add_argument('--verify-only', action='store_true', help='compare with the existing scenario without writing')
    args = parser.parse_args()
    duration = args.hours * 3600
    name = f'KONA{args.hours}H'
    length = f'{args.hours:02}:00:00'
    target = OUTPUT_DIR / name
    if args.verify_only and not target.is_file():
        parser.exit(2, f'校验目标不存在：{target}。请去掉 --verify-only 后生成。\n')
    source_header, source = read_native(INPUT_DIR / 'HAWAII')
    rinex = read_rinex(INPUT_DIR / 'auto1410.07n', GPS_WEEK)
    pages = [(decode_frame(source,frame*50+30,0),decode_frame(source,frame*50+40,0)) for frame in range(25)]
    assert len({p[1][2]>>16 for p in pages}) == 25
    plan = plan_frames(rinex, duration)
    print('planned',len(plan),'30s frames using PRNs',sorted({e['prn'] for f in plan for e in f}),flush=True)
    payload = write_body(plan,pages)
    verify(payload, plan, duration)
    header = source_header.replace(b'|NAME=KONA|', f'|NAME={name}|'.encode('ascii')).replace(
        b'|DURATION=00:30:00', f'|DURATION={length}'.encode('ascii')) + b'>'
    result = header+payload
    if args.verify_only or target.exists():
        if target.read_bytes() != result:
            raise ValueError(f'{target} differs from the regenerated scenario')
        action = 'Verified'
    else:
        OUTPUT_DIR.mkdir(exist_ok=True)
        with target.open('xb') as output:
            output.write(result)
        action = 'Generated'
    print(action, target, len(result), 'bytes, SHA256', sha256(result).hexdigest())


if __name__ == '__main__':
    main()
