"""Trial decoder for the per-tile packed streams in an xflash (xCORE-200, QSPI) image.

Token format first inferred from known plaintext (USB string table), then CONFIRMED on
2026-11-26 by disassembling the image's own decompressor with XMOS xobjdump
(xtc/dis/core1-packed-tail.txt):
  E1 b      : b==0 -> literal E1 ; else copy len=(b>>4)+3 from distance 2*(b&15)
  E2 b      : b==0 -> literal E2 ; else copy len=(b>>6)+3 from distance 2*(b&63)+30
  E3 b1 b2  : copy len=(b1>>4)+3 from distance 2*(((b1&15)<<8)|b2)+30   (b1==b2==0 -> literal E3 ?)
  anything else: literal byte
E1/E2/E3 differ per stream and are passed on the command line.

Usage: python -I unlz.py <nibswapped.bin> <start> <end> <E1> <E2> <E3> <out.bin> [trace]
"""
import sys


def unlz(src, e1, e2, e3, trace=None, e3_lit_len=2):
    out = bytearray()
    i = 0
    bad = 0
    n = len(src)
    stats = {"lit": 0, "e1": 0, "e2": 0, "e3": 0, "bad": 0}

    def copy(dist, ln, pos):
        nonlocal bad
        if dist == 0 or dist > len(out):
            bad += 1
            stats["bad"] += 1
            if trace is not None:
                trace.append("BAD ref at src %x out %x dist %d len %d" % (pos, len(out), dist, ln))
            out.extend(b"\xEE" * ln)
            return
        for _ in range(ln):
            out.append(out[-dist])

    while i < n:
        c = src[i]
        if c == e1 and i + 1 < n:
            b = src[i + 1]
            if b == 0:
                out.append(c)
                stats["lit"] += 1
            else:
                copy(2 * (b & 15), (b >> 4) + 3, i)
                stats["e1"] += 1
            i += 2
        elif c == e2 and i + 1 < n:
            b = src[i + 1]
            if b == 0:
                out.append(c)
                stats["lit"] += 1
            else:
                copy(2 * (b & 63) + 30, (b >> 6) + 3, i)
                stats["e2"] += 1
            i += 2
        elif c == e3 and i + 2 < n:
            b1, b2 = src[i + 1], src[i + 2]
            if b1 == 0 and e3_lit_len == 2:
                out.append(c)
                stats["lit"] += 1
                i += 2
                continue
            if b1 == 0 and b2 == 0:
                out.append(c)
                stats["lit"] += 1
            else:
                copy(2 * (((b1 & 15) << 8) | b2) + 30, (b1 >> 4) + 3, i)
                stats["e3"] += 1
            i += 3
        else:
            out.append(c)
            stats["lit"] += 1
            i += 1
    return bytes(out), stats


if __name__ == "__main__":
    b = open(sys.argv[1], "rb").read()
    start, end = int(sys.argv[2], 0), int(sys.argv[3], 0)
    e1, e2, e3 = (int(x, 0) for x in sys.argv[4:7])
    tr = [] if len(sys.argv) > 8 else None
    out, stats = unlz(b[start:end], e1, e2, e3, tr)
    open(sys.argv[7], "wb").write(out)
    print("in %d bytes -> out %d bytes" % (end - start, len(out)), stats)
    if tr:
        print("\n".join(tr[:60]))
