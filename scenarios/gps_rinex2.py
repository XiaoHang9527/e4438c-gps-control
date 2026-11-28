from bisect import bisect_right
from collections import defaultdict
from datetime import datetime
import math


GPS_EPOCH = datetime(1980, 1, 6)
WEEK_SECONDS = 604800
URA_METERS = (2.4, 3.4, 4.85, 6.85, 9.65, 13.65, 24, 48, 96, 192, 384, 768, 1536, 3072, 6144)


def fields(line, offset, count):
    fields = [line[offset + 19*i:offset + 19*(i+1)].strip().replace('D', 'E') for i in range(count)]
    return [float(part) if part else 0.0 for part in fields]


def read_rinex(path, expected_week):
    lines = path.read_text(encoding='ascii').splitlines()
    end = next(i for i, line in enumerate(lines) if 'END OF HEADER' in line)
    data = [line for line in lines[end+1:] if line.strip()]
    assert int(float(lines[0][:9])) == 2 and len(data) % 8 == 0
    unique = defaultdict(dict)
    for block_start in range(0, len(data), 8):
        block = data[block_start:block_start+8]
        prn, yy, month, day, hour, minute, sec = block[0][:22].split()
        stamp = datetime(2000 + int(yy), int(month), int(day), int(hour), int(minute), int(float(sec)))
        week, toc = divmod(int((stamp-GPS_EPOCH).total_seconds()), WEEK_SECONDS)
        if week != expected_week:
            continue
        af0, af1, af2 = fields(block[0], 22, 3)
        iode, crs, dn, m0 = fields(block[1], 3, 4)
        cuc, ecc, cus, sqrt_a = fields(block[2], 3, 4)
        toe, cic, omega0, cis = fields(block[3], 3, 4)
        i0, crc, w, omegad = fields(block[4], 3, 4)
        idot, code_l2, toe_week, l2p = fields(block[5], 3, 4)
        ura, health, tgd, iodc = fields(block[6], 3, 4)
        tx, fit, _, _ = fields(block[7], 3, 4)
        if health or not 1 <= int(prn) <= 32 or not 5100 < sqrt_a < 5200 or not 0 <= ecc < .04:
            continue
        if int(iode) != int(iodc) & 255 or int(toe_week) != week:
            continue
        if int(toe) % 16 or int(toc) % 16:
            continue
        eph = dict(prn=int(prn), week=week, toc=toc, toe=int(toe), af0=af0, af1=af1, af2=af2,
                   iode=int(iode), crs=crs, dn=dn, m0=m0, cuc=cuc, e=ecc, cus=cus, sqrt_a=sqrt_a,
                   cic=cic, omega0=omega0, cis=cis, i0=i0, crc=crc, w=w, omegad=omegad, idot=idot,
                   code_l2=int(code_l2), l2p=int(l2p), ura=next((i for i,m in enumerate(URA_METERS) if ura<=m),15),
                   health=int(health), tgd=tgd, iodc=int(iodc), tx=int(tx), fit=fit)
        unique[int(prn)].setdefault(toc, eph)
    return {prn: (sorted(by_toc), [by_toc[t] for t in sorted(by_toc)]) for prn, by_toc in sorted(unique.items())}


def ephemeris_at(entries, tow):
    times, values = entries
    pos = bisect_right(times, tow) - 1
    if pos < 0:
        return None
    candidate = values[pos]
    if abs(tow - candidate['toe']) > 7350 or abs(tow - candidate['toc']) > 7350:
        return None
    return candidate


def encode_ephemeris(eph):
    def scale(key, unit, bits, signed=True):
        value = int(round(eph[key] / unit))
        limit = 1 << (bits-1 if signed else bits)
        if not (-limit if signed else 0) <= value < limit:
            raise ValueError((key, value, bits, eph['prn'], eph['toc']))
        return value & ((1 << bits) - 1)

    two31 = math.pi * 2**-31
    two43 = math.pi * 2**-43
    iode, iodc = eph['iode'], eph['iodc']
    m0 = scale('m0', two31, 32)
    ecc = scale('e', 2**-33, 32, False)
    sqrta = scale('sqrt_a', 2**-19, 32, False)
    node = scale('omega0', two31, 32)
    inc = scale('i0', two31, 32)
    arg = scale('w', two31, 32)
    tlm = 0x8b0000
    return (
        [tlm, 0, (eph['week'] % 1024)<<14 | eph['code_l2']<<12 | eph['ura']<<8 | eph['health']<<2 | (iodc>>8),
         eph['l2p']<<23, 0, 0, scale('tgd', 2**-31, 8),
         (iodc & 255)<<16 | scale('toc', 16, 16, False),
         scale('af2', 2**-55, 8)<<16 | scale('af1', 2**-43, 16), scale('af0', 2**-31, 22)<<2],
        [tlm, 0, iode<<16 | scale('crs', 2**-5, 16),
         scale('dn', two43, 16)<<8 | m0>>24, m0 & 0xffffff,
         scale('cuc', 2**-29, 16)<<8 | ecc>>24, ecc & 0xffffff,
         scale('cus', 2**-29, 16)<<8 | sqrta>>24, sqrta & 0xffffff,
         scale('toe', 16, 16, False)<<8 | int(eph['fit']>4)<<7],
        [tlm, 0, scale('cic', 2**-29, 16)<<8 | node>>24, node & 0xffffff,
         scale('cis', 2**-29, 16)<<8 | inc>>24, inc & 0xffffff,
         scale('crc', 2**-5, 16)<<8 | arg>>24, arg & 0xffffff,
         scale('omegad', two43, 24), iode<<16 | scale('idot', two43, 14)<<2],
    )
