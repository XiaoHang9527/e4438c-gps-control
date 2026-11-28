from pathlib import Path
import math
import struct

SCENARIO_DIR = Path(__file__).resolve().parent
INPUT_DIR = SCENARIO_DIR / 'inputs'
OUTPUT_DIR = SCENARIO_DIR / 'generated'
C = 299792458.0
MU = 3.986005e14
OMEGA = 7.2921151467e-5


def read_native(path):
    header, payload = path.read_bytes().split(b'>', 1)
    return header, payload


def rec(payload, index, channel):
    pos = index * 144 + channel * 18
    return payload[pos:pos + 18]


def nav_word(blob):
    low, high = struct.unpack_from('>HH', blob)
    return (high << 16) | low


def decode_frame(payload, start, channel):
    previous = nav_word(rec(payload, start - 1, channel)) if start else 0
    values = []
    for index in range(start, start + 10):
        word = nav_word(rec(payload, index, channel))
        uncomplemented = word ^ (0x3fffffc0 if previous & 1 else 0)
        values.append((uncomplemented >> 6) & 0xffffff)
        previous = word
    return values


def signed(raw, bits, scale):
    raw &= (1 << bits) - 1
    if raw >> (bits - 1):
        raw -= 1 << bits
    return raw * scale


def decode_eph(f1, f2, f3):
    semi2_31 = math.pi * 2**-31
    semi2_43 = math.pi * 2**-43
    return dict(
        week=f1[2] >> 14,
        toc=(f1[7] & 0xffff) * 16,
        toe=(f2[9] >> 8) * 16,
        tgd=signed(f1[6], 8, 2**-31),
        af0=signed(f1[9] >> 2, 22, 2**-31),
        af1=signed(f1[8], 16, 2**-43),
        af2=signed(f1[8] >> 16, 8, 2**-55),
        crs=signed(f2[2], 16, 2**-5),
        dn=signed(f2[3] >> 8, 16, semi2_43),
        m0=signed(((f2[3] & 255) << 24) | f2[4], 32, semi2_31),
        cuc=signed(f2[5] >> 8, 16, 2**-29),
        e=(((f2[5] & 255) << 24) | f2[6]) * 2**-33,
        cus=signed(f2[7] >> 8, 16, 2**-29),
        sqrt_a=(((f2[7] & 255) << 24) | f2[8]) * 2**-19,
        cic=signed(f3[2] >> 8, 16, 2**-29),
        omega0=signed(((f3[2] & 255) << 24) | f3[3], 32, semi2_31),
        cis=signed(f3[4] >> 8, 16, 2**-29),
        i0=signed(((f3[4] & 255) << 24) | f3[5], 32, semi2_31),
        crc=signed(f3[6] >> 8, 16, 2**-5),
        w=signed(((f3[6] & 255) << 24) | f3[7], 32, semi2_31),
        omegad=signed(f3[8], 24, semi2_43),
        idot=signed(f3[9] >> 2, 14, semi2_43),
    )


def sat(e, sec):
    dt = (sec - e['toe'] + 302400) % 604800 - 302400
    axis = e['sqrt_a']**2
    m = e['m0'] + (math.sqrt(MU / axis**3) + e['dn']) * dt
    ecc = m
    for _ in range(8):
        ecc -= (ecc - e['e'] * math.sin(ecc) - m) / (1 - e['e'] * math.cos(ecc))
    v = math.atan2(math.sqrt(1 - e['e']**2) * math.sin(ecc), math.cos(ecc) - e['e'])
    phi = v + e['w']
    sn, cs = math.sin(2 * phi), math.cos(2 * phi)
    u = phi + e['cus'] * sn + e['cuc'] * cs
    r = axis * (1 - e['e'] * math.cos(ecc)) + e['crs'] * sn + e['crc'] * cs
    i = e['i0'] + e['idot'] * dt + e['cis'] * sn + e['cic'] * cs
    omega = e['omega0'] + (e['omegad'] - OMEGA) * dt - OMEGA * e['toe']
    x = r * math.cos(u)
    y = r * math.sin(u)
    dclk = (sec - e['toc'] + 302400) % 604800 - 302400
    clock = e['af0'] + dclk * (e['af1'] + dclk * e['af2']) - 4.442807633e-10 * e['e'] * e['sqrt_a'] * math.sin(ecc) - e['tgd']
    return (x * math.cos(omega) - y * math.cos(i) * math.sin(omega), x * math.sin(omega) + y * math.cos(i) * math.cos(omega), y * math.sin(i)), clock


def ecef(lat, lon, alt):
    lat, lon = math.radians(lat), math.radians(lon)
    a, e2 = 6378137, 0.00669437999014
    radius = a / math.sqrt(1 - e2 * math.sin(lat)**2)
    return (radius + alt) * math.cos(lat) * math.cos(lon), (radius + alt) * math.cos(lat) * math.sin(lon), ((1 - e2) * radius + alt) * math.sin(lat)


def range_at(e, sec, xyz):
    position, _ = sat(e, sec)
    distance = math.dist(position, xyz)
    for _ in range(3):
        flight_time = distance / C
        (x, y, z), clock = sat(e, sec - flight_time)
        angle = OMEGA * flight_time
        rotated = (x * math.cos(angle) + y * math.sin(angle), y * math.cos(angle) - x * math.sin(angle), z)
        distance = math.dist(rotated, xyz)
    return distance, distance - C * clock


def elevation(e, sec, xyz, lat, lon):
    position, _ = sat(e, sec)
    line = tuple(a - b for a, b in zip(position, xyz))
    lat, lon = math.radians(lat), math.radians(lon)
    up = math.cos(lat) * math.cos(lon), math.cos(lat) * math.sin(lon), math.sin(lat)
    return math.degrees(math.asin(sum(a*b for a,b in zip(line, up)) / math.hypot(*line)))


def source_ephemerides(payload):
    out = {}
    for index in range(0, 3000 - 20, 50):
        for channel in range(8):
            prn = rec(payload, index, channel)[5]
            if prn in out or any(rec(payload, i, channel)[5] != prn for i in range(index, index + 30)):
                continue
            frames = tuple(decode_frame(payload, index+k, channel) for k in (0, 10, 20))
            if any((frame[1]>>2)&7 != sub for sub,frame in enumerate(frames,1)):
                continue
            eph = decode_eph(*frames)
            if 5100 < eph['sqrt_a'] < 5200 and 0 <= eph['e'] < .03:
                out[prn] = eph, frames
    return out


if __name__ == '__main__':
    head, p = read_native(INPUT_DIR / 'HAWAII')
    receiver = ecef(19.818888, -155.988055, 100)
    for ch in range(8):
        eph = decode_eph(*(decode_frame(p, k, ch) for k in (0, 10, 20)))
        print('prn', rec(p, 0, ch)[5], 'toe', eph['toe'], 'toc', eph['toc'], 'week', eph['week'], 'sqrt_a', eph['sqrt_a'])
        for t in (0, 1, 50, 200, 500):
            row = rec(p, t, ch)
            if row[5] != rec(p, 0, ch)[5]:
                break
            v = [int.from_bytes(row[a:b], 'big', signed=sgn) for a,b,sgn in ((6,10,False), (6,12,False),(10,12,False),(12,14,True),(14,16,True),(16,18,True))]
            time = 90000 + t * .6
            geometric, calculated = range_at(eph, time, receiver)
            next_geometric, next_calculated = range_at(eph, time + .6, receiver)
            print(t, v, round(geometric, 3), round(calculated, 3), round((next_calculated-calculated)/.6, 3), 'rho/u32', round(calculated / v[0], 9))
