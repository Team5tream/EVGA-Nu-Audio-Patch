"""Unpack an EVGA NU Audio XMOS firmware image as shipped in the installer into RAM images.

Layout (confirmed 2026-11-26 with XMOS `xflash --analyze` and by disassembling the image's own
self-extractor with `xobjdump`):
  * every byte nibble-swapped (xflash quad-SPI storage format)
  * xflash image header, switch-setup program, then one self-extracting image per tile
  * each tile image = 0x36-byte stub (copies the image to the top of RAM and jumps to its tail)
    + LZ stream + 0xA0-byte tail (decompressor + jump to 0x40000 + CRC word)
  * the decompressor writes its output to RAM starting at 0x40000 and then jumps there
The three escape bytes are immediates in the decompressor; they are read from it here and the
LZ stream is decoded with unlz.py.

Output: <prefix>.tileN.ram.bin  (byte 0 = RAM address 0x40000)

Usage: python -I unpack.py <image.bin> <outdir> <prefix>
"""
import sys, os, struct, hashlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from unlz import unlz

STUB, TAIL, RAM_BASE = 0x36, 0xA0, 0x40000
T = bytes(((x & 0x0F) << 4) | (x >> 4) for x in range(256))
raw = open(sys.argv[1], "rb").read()
outdir, prefix = sys.argv[2], sys.argv[3]
b = raw.translate(T)
w = lambda o: struct.unpack_from("<I", b, o)[0]


def ldc_imms(code, n):
    """Decode n consecutive 'ldc rX, imm' (optionally pfix-prefixed) at the start of code."""
    out, o = [], 0
    while len(out) < n:
        h = struct.unpack_from("<H", code, o)[0]
        pfx = 0
        if (h >> 10) == 0x3C:
            pfx = h & 0x3FF
            o += 2
            h = struct.unpack_from("<H", code, o)[0]
        assert (h >> 10) == 0x1A, "expected ldc, got %04x" % h
        out.append((pfx << 6) | (h & 63))
        o += 2
    return out


assert w(0) == 0x00FF51DE, "unexpected tag %08x" % w(0)
print("image", sys.argv[1], "sha256", hashlib.sha256(raw).hexdigest())
print("tag %08x features %08x imageSize %x version %d imageLength %x cores %d" % (w(0), w(12), w(16), w(20), w(24), w(28)))
sw, ce = w(44), w(48)
sw_off, sw_words = w(sw), w(sw + 4)
print("switch-setup program: file %x..%x (%d bytes)" % (sw_off, sw_off + 4 * sw_words, 4 * sw_words))
open(os.path.join(outdir, prefix + ".switch-setup.bin"), "wb").write(b[sw_off:sw_off + 4 * sw_words])

for t in range(w(28)):
    off, ident, words = w(ce + 12 * t), w(ce + 12 * t + 4), w(ce + 12 * t + 8)
    s = b[off:off + 4 * words]
    # the decompressor starts with ldc r0,E1; ldc r1,E2; ldc r2,E3; its distance from the end
    # varies by a few bytes of padding, so look for it near the expected place
    tail_at = None
    for cand in range(len(s) - TAIL - 8, len(s) - TAIL + 9):
        try:
            regs = []
            o = cand
            for _ in range(3):
                h = struct.unpack_from("<H", s, o)[0]
                if (h >> 10) == 0x3C:
                    o += 2
                    h = struct.unpack_from("<H", s, o)[0]
                assert (h >> 10) == 0x1A
                regs.append((h >> 6) & 15)
                o += 2
            assert regs == [0, 1, 2] and (struct.unpack_from("<H", s, o)[0] >> 10) == 0x37
            tail_at = cand
            break
        except AssertionError:
            continue
    assert tail_at is not None, "decompressor not found"
    e1, e2, e3 = ldc_imms(s[tail_at:], 3)
    out, st = unlz(s[STUB:tail_at], e1, e2, e3)
    name = "%s.tile%d.ram.bin" % (prefix, t)
    open(os.path.join(outdir, name), "wb").write(out)
    print("core %d id %08x: file %x..%x packed %d -> RAM image %d bytes (0x%x..0x%x); escapes %02x %02x %02x; tokens %s; sha256 %s -> %s"
          % (t, ident, off, off + 4 * words, len(s), len(out), RAM_BASE, RAM_BASE + len(out), e1, e2, e3, st,
             hashlib.sha256(out).hexdigest()[:16], name))
