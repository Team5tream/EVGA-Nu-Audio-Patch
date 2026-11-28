"""Show how a range of RAM bytes of a tile is produced by the packed LZ stream, and which later
match tokens copy FROM that range (so an in-place edit of the packed bytes can be judged safe).
Usage: python -I tokenmap.py <image.bin> <core index> <ram_lo> <ram_hi>
"""
import sys, struct

STUB, RAM = 0x36, 0x40000
T = bytes(((x & 0x0F) << 4) | (x >> 4) for x in range(256))
b = open(sys.argv[1], "rb").read().translate(T)
idx, lo, hi = int(sys.argv[2]), int(sys.argv[3], 0), int(sys.argv[4], 0)
w = lambda o: struct.unpack_from("<I", b, o)[0]
ce = w(48)
off, words = w(ce + 12 * idx), w(ce + 12 * idx + 8)
s = b[off:off + 4 * words]
# escapes from the decompressor (three ldc at its start); located as in unpack.py
tail_at = None
for cand in range(len(s) - 0xA0 - 8, len(s) - 0xA0 + 9):
    hs = [struct.unpack_from("<H", s, cand + 2 * k)[0] for k in range(7)]
    if hs[0] >> 10 == 0x3C and hs[1] >> 10 == 0x1A and hs[2] >> 10 == 0x3C and hs[3] >> 10 == 0x1A and hs[4] >> 10 == 0x3C and hs[5] >> 10 == 0x1A and hs[6] >> 10 == 0x37:
        tail_at = cand
        break
assert tail_at is not None
e = [((struct.unpack_from("<H", s, tail_at + 4 * k)[0] & 0x3FF) << 6) | (struct.unpack_from("<H", s, tail_at + 4 * k + 2)[0] & 63) for k in range(3)]
e1, e2, e3 = e
i, out = STUB, 0
tokens = []
while i < tail_at:
    c = s[i]
    if c == e1 and s[i + 1]:
        ln, dist, n = (s[i + 1] >> 4) + 3, 2 * (s[i + 1] & 15), 2
    elif c == e2 and s[i + 1]:
        ln, dist, n = (s[i + 1] >> 6) + 3, 2 * (s[i + 1] & 63) + 30, 2
    elif c == e3 and s[i + 1]:
        ln, dist, n = (s[i + 1] >> 4) + 3, 2 * (((s[i + 1] & 15) << 8) | s[i + 2]) + 30, 3
    elif c in (e1, e2, e3):
        ln, dist, n = 1, 0, 2
    else:
        ln, dist, n = 1, 0, 1
    tokens.append((out, ln, dist, i, n))
    out += ln
    i += n
print("escapes %02x %02x %02x; packed core at file 0x%x; stream %x..%x" % (e1, e2, e3, off, STUB, tail_at))
print("tokens producing RAM 0x%x..0x%x:" % (lo, hi - 1))
for o, ln, dist, pi, n in tokens:
    a = RAM + o
    if a < hi and a + ln > lo:
        kind = "literal" if not dist and n == 1 else "escaped literal" if not dist else "MATCH len %d dist %d (from 0x%x)" % (ln, dist, a - dist)
        print("  RAM %x..%x  packed off 0x%x (file 0x%x) bytes %s  %s" % (a, a + ln - 1, pi, off + pi, s[pi:pi + n].hex(), kind))
print("later match tokens that copy from that range:")
cnt = 0
for o, ln, dist, pi, n in tokens:
    if dist:
        src = RAM + o - dist
        if src < hi and src + ln > lo:
            cnt += 1
            print("  RAM %x..%x copies from %x..%x (packed off 0x%x)" % (RAM + o, RAM + o + ln - 1, src, src + ln - 1, pi))
print("  none" if not cnt else "  %d token(s)" % cnt)
