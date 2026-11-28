"""Swap the two nibbles of every byte (xflash stores QSPI images nibble-swapped).
Usage: python -I nibswap.py <in.bin> <out.bin>
"""
import sys

T = bytes(((x & 0x0F) << 4) | (x >> 4) for x in range(256))
data = open(sys.argv[1], "rb").read().translate(T)
open(sys.argv[2], "wb").write(data)
print(len(data), "bytes written to", sys.argv[2])
