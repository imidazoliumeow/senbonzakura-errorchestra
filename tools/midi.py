"""Minimal standard-MIDI-file reader (no dependencies)."""
import struct

def read_midi(path):
    data = open(path, 'rb').read()
    assert data[:4] == b'MThd', 'not a MIDI file'
    hl, fmt, ntrk, div = struct.unpack('>IHHH', data[4:14])
    pos = 8 + hl
    tracks = []
    for _ in range(ntrk):
        while data[pos:pos + 4] != b'MTrk':   # skip unknown chunks
            pos += 8 + struct.unpack('>I', data[pos + 4:pos + 8])[0]
        ln = struct.unpack('>I', data[pos + 4:pos + 8])[0]
        tr = data[pos + 8:pos + 8 + ln]; pos += 8 + ln
        evs, i, tick, status = [], 0, 0, 0
        def vlq():
            nonlocal i
            v = 0
            while True:
                b = tr[i]; i += 1
                v = (v << 7) | (b & 0x7F)
                if b < 0x80: return v
        while i < len(tr):
            tick += vlq()
            b = tr[i]
            if b == 0xFF:
                typ = tr[i + 1]; i += 2; l = vlq(); body = tr[i:i + l]; i += l
                evs.append((tick, 'meta', typ, body))
            elif b in (0xF0, 0xF7):
                i += 1; l = vlq(); i += l
            else:
                if b >= 0x80: status = b; i += 1
                hi = status & 0xF0; ch = status & 0x0F
                n = 1 if hi in (0xC0, 0xD0) else 2
                d = tr[i:i + n]; i += n
                evs.append((tick, 'midi', status, ch, bytes(d)))
        tracks.append(evs)
    return div, tracks

def notes(div, tracks):
    """-> list of (start_tick, end_tick, pitch, velocity, channel, track_index), tempo map, track names, programs"""
    out, tempos, names, progs = [], [], {}, {}
    for ti, evs in enumerate(tracks):
        on = {}
        for e in evs:
            if e[1] == 'meta':
                if e[2] == 0x51: tempos.append((e[0], int.from_bytes(e[3], 'big')))
                if e[2] == 0x03: names[ti] = e[3].decode('latin-1', 'replace')
                continue
            tick, _, st, ch, d = e
            hi = st & 0xF0
            if hi == 0xC0: progs[(ti, ch)] = d[0]
            if hi == 0x90 and d[1] > 0: on.setdefault((ch, d[0]), []).append((tick, d[1]))
            elif hi == 0x80 or (hi == 0x90 and d[1] == 0):
                k = (ch, d[0])
                if on.get(k):
                    s, v = on[k].pop(0)
                    out.append((s, tick, d[0], v, ch, ti))
    out.sort()
    tempos.sort()
    return out, tempos, names, progs
