"""Build a patched copy of the EVGA NU Audio 0.32 firmware image. FILE WORK ONLY: this script
never talks to hardware. The output has NOT been run on a card.

What the patch does (tile 1, RAM addresses):
  A. 0x44172  ldw r0, sp[0x36]  ->  ldc r0, 0
       the USB stack's power-mode argument becomes 0 (bus-powered): no wait for the VBUS
       "B-valid" flag before attach, no VBUS polling during suspend.
  B. 0x444F4  bf r0, <bus path>  ->  bu 0x44508 ; nop
     0x44508  mov r0, r8 ; mov r1, r10 ; ldc r2, 0x50 ; ldc r3, 6 ; bl 0x44BC4 ; bu 0x44598
       before every attach, write PHY register 0x50 = 6 (VBUSVLDEXTSEL | VBUSVLDEXT), the
       "remove requirement for VBUS in bus-powered mode" write that XMOS's newer lib_xud
       does for xCORE-200. Then continue on the stack's own bus-powered path at 0x44598.
     The block sits in the now-unreachable VBUS wait loop.

Every changed byte is a plain literal in the packed stream and is not the source of any later
back-reference (checked with tokenmap.py), so the packed image is edited in place and its
length does not change. Core 1 CRC and the header image CRC are then recomputed (xmoscrc.py).

Usage: python -I build_patch.py <original 0x032 .bin> <output .bin>
"""
import sys, os, struct, hashlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import xmoscrc
from unlz import unlz

ORIG_SHA256 = "6303110bb43d30e678d1e4e2b856a771c8179c189f28817dc3955bf1ca66d030"
RAM, STUB, CORE = 0x40000, 0x36, 1
T = bytes(((x & 0x0F) << 4) | (x >> 4) for x in range(256))

# (RAM address, original bytes, new bytes, meaning)
EDITS = [
    (0x44172, "365c", "0068", "ldw r0, sp[0x36] -> ldc r0, 0"),
    (0x444F4, "01f01078", "0973ff17", "bf r0, 0x44598 -> bu 0x44508 ; nop"),
    (0x44508, "c888e069433ac0914891e89138f1a06a",
              "8091" "9891" "01f09068" "c668" "58d3" "01f00073",
     "mov r0,r8 ; mov r1,r10 ; ldc r2,0x50 ; ldc r3,6 ; bl 0x44BC4 ; bu 0x44598"),
]

raw = open(sys.argv[1], "rb").read()
assert hashlib.sha256(raw).hexdigest() == ORIG_SHA256, "input is not the shipped 0.32 image"
img = bytearray(raw.translate(T))
w = lambda o: struct.unpack_from("<I", img, o)[0]
ce = w(48)
coff, cwords = w(ce + 12 * CORE), w(ce + 12 * CORE + 8)
core = img[coff:coff + 4 * cwords]

# decompressor location and escape bytes (three prefixed ldc at its start, then ldap)
tail_at = None
for cand in range(len(core) - 0xA0 - 8, len(core) - 0xA0 + 9):
    hs = [struct.unpack_from("<H", core, cand + 2 * k)[0] for k in range(7)]
    if [h >> 10 for h in hs] == [0x3C, 0x1A, 0x3C, 0x1A, 0x3C, 0x1A, 0x37]:
        tail_at = cand
        break
assert tail_at is not None
esc = [((struct.unpack_from("<H", core, tail_at + 4 * k)[0] & 0x3FF) << 6) | (struct.unpack_from("<H", core, tail_at + 4 * k + 2)[0] & 63) for k in range(3)]
e1, e2, e3 = esc

# map every output (RAM) byte to the packed byte that produces it, when it is a plain literal
lit_at = {}
sources = set()
i, out = STUB, 0
while i < tail_at:
    c = core[i]
    if c == e1 and core[i + 1]:
        ln, dist, n = (core[i + 1] >> 4) + 3, 2 * (core[i + 1] & 15), 2
    elif c == e2 and core[i + 1]:
        ln, dist, n = (core[i + 1] >> 6) + 3, 2 * (core[i + 1] & 63) + 30, 2
    elif c == e3 and core[i + 1]:
        ln, dist, n = (core[i + 1] >> 4) + 3, 2 * (((core[i + 1] & 15) << 8) | core[i + 2]) + 30, 3
    elif c in esc:
        ln, dist, n = 1, 0, 2
    else:
        ln, dist, n = 1, 0, 1
        lit_at[out] = i
    if dist:
        sources.update(range(out - dist, out - dist + ln))
    out += ln
    i += n

before, _ = unlz(bytes(core[STUB:tail_at]), e1, e2, e3)
for addr, old, new, what in EDITS:
    old, new = bytes.fromhex(old), bytes.fromhex(new)
    assert len(old) == len(new)
    for k in range(len(new)):
        o = addr - RAM + k
        assert before[o] == old[k], "unexpected original byte at RAM %x" % (addr + k)
        assert o in lit_at, "RAM %x is not a plain literal in the packed stream" % (addr + k)
        assert o not in sources, "RAM %x is copied by a later back-reference" % (addr + k)
        assert new[k] not in esc, "new byte %02x at RAM %x collides with an escape value" % (new[k], addr + k)
        core[lit_at[o]] = new[k]
    print("RAM %x (file 0x%x): %s -> %s   %s" % (addr, coff + lit_at[addr - RAM], old.hex(), new.hex(), what))

after, st = unlz(bytes(core[STUB:tail_at]), e1, e2, e3)
assert st["bad"] == 0 and len(after) == len(before)
diff = [k for k in range(len(after)) if after[k] != before[k]]
expect = sorted(a - RAM + k for a, o, n, _ in EDITS for k in range(len(o) // 2) if bytes.fromhex(o)[k] != bytes.fromhex(n)[k])
assert diff == expect, "unpacked image differs outside the intended bytes"
print("unpacked tile 1 differs from the original in exactly %d bytes, all intended" % len(diff))

struct.pack_into("<I", core, len(core) - 4, xmoscrc.section_crc(bytes(core)))
img[coff:coff + len(core)] = core
struct.pack_into("<I", img, 8, xmoscrc.image_crc(bytes(img)))
assert xmoscrc.page_crc(bytes(img)) == w(4), "page CRC changed unexpectedly"
print("checksums after patch:")
assert xmoscrc.report(bytes(img))
outraw = bytes(img).translate(T)
assert len(outraw) == len(raw)
open(sys.argv[2], "wb").write(outraw)
changed = [k for k in range(len(raw)) if raw[k] != outraw[k]]
print("file bytes changed: %d (offsets %s)" % (len(changed), ", ".join("0x%x" % k for k in changed)))
print("wrote", sys.argv[2], "sha256", hashlib.sha256(outraw).hexdigest())
