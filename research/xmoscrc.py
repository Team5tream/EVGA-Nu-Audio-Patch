"""Checksums of an xflash (tools 14, xCORE-200) image, worked out on 2026-11-26 by differencing
the 0.31 and 0.32 EVGA images and confirmed by `xflash --analyze` reporting GOOD on a
re-computed image.

All use the ordinary reflected CRC-32 polynomial 0xEDB88320, bytes in file order (on the
nibble-swapped image), start value 0xDEBB20E3, result inverted:

  page CRC   (header word 1) covers bytes 12..255
  image CRC  (header word 2) covers bytes 12..imageLength-1
  section CRC (last word of the switch-setup program and of each core image) covers
             a 32-bit little-endian count (= number of words in the section minus 1)
             followed by the section without its last word
"""
import struct

POLY = 0xEDB88320
START = 0xDEBB20E3
_TAB = []
for _i in range(256):
    _c = _i
    for _ in range(8):
        _c = (_c >> 1) ^ (POLY if _c & 1 else 0)
    _TAB.append(_c)


def _run(data, crc=START):
    for x in data:
        crc = (crc >> 8) ^ _TAB[(crc ^ x) & 0xFF]
    return crc ^ 0xFFFFFFFF


def page_crc(img):
    return _run(img[12:256])


def image_crc(img):
    length = struct.unpack_from("<I", img, 24)[0]
    return _run(img[12:length])


def section_crc(section):
    """section = whole section including its trailing CRC word."""
    words = len(section) // 4
    return _run(struct.pack("<I", words - 1) + section[:-4])


def sections(img):
    """Yield (name, offset, length_bytes) for the switch-setup program and each core image."""
    w = lambda o: struct.unpack_from("<I", img, o)[0]
    sw, ce = w(44), w(48)
    yield "switch-setup", w(sw), 4 * w(sw + 4)
    for t in range(w(28)):
        yield "core %d" % t, w(ce + 12 * t), 4 * w(ce + 12 * t + 8)


def report(img):
    w = lambda o: struct.unpack_from("<I", img, o)[0]
    ok = True
    rows = [("page CRC", w(4), page_crc(img)), ("image CRC", w(8), image_crc(img))]
    for name, off, ln in sections(img):
        rows.append((name + " CRC", w(off + ln - 4), section_crc(img[off:off + ln])))
    for name, stored, calc in rows:
        good = stored == calc
        ok &= good
        print("  %-18s stored %08x computed %08x %s" % (name, stored, calc, "ok" if good else "MISMATCH"))
    return ok


if __name__ == "__main__":
    import sys
    T = bytes(((x & 0x0F) << 4) | (x >> 4) for x in range(256))
    for p in sys.argv[1:]:
        print(p)
        print("  all checksums reproduce" if report(open(p, "rb").read().translate(T)) else "  NOT all reproduced")
