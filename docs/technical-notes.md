# Technical notes

How the cause was found, what the patch changes, and what was measured. "Measured" means seen in
a file, a tool's output or a USB trace. "Inferred" means a conclusion that was not directly
observed.

## The card

- XMOS xCORE-200 two-tile USB audio processor (inferred: XU216-512-TQ128) with an IS25LP016D
  quad-SPI flash, behind an ASMedia ASM1142 xHCI controller on the same PCIe card. Windows sees
  a USB audio device, VID 3842 PID 3100, on port 3 of that controller's root hub.
- Driver: Thesycon TUSBAudio 4.66.0, branded for EVGA.
- EVGA's installer 0.2.1.14 ships two firmware files, 0.31 and 0.32. They are XMOS `xflash`
  upgrade images (version 1), stored nibble-swapped, each with a switch-setup program and two
  self-extracting, LZ-packed tile images. They are not encrypted.
- The firmware is built on XMOS's `lib_xua` and `lib_xud`. Tile 1 holds the USB stack. Tile 0
  holds EVGA's control code (levels, routing, lighting). The 0.31 and 0.32 tile 1 images differ
  in two bytes, the version number in the device descriptors.

## What the stock firmware does

Addresses are RAM addresses in tile 1 of 0.32 (image base `0x40000`).

1. The USB stack's main function at `0x44150` is called with power mode 1, "self-powered"
   (argument stored by the caller at `0x40E22`, read at `0x44172`). Measured in the disassembly
   and at run time in XMOS's simulator.
2. In that mode, immediately before it enables the pull-up, the stack loops at
   `0x444F8`-`0x44536`: read PHY register `0x14`, test bit 5, wait 200 µs, repeat. Bit 5 is the
   PHY's "B-valid" flag, its view of the voltage on the chip's `USB_VBUS` pin. There is no
   timeout. This matches "Wait for VBUS before enabling pull-up" in `XUD_Manager_loop` of XMOS's
   `lib_xud`.
3. With the pull-up off the host sees an empty port, which is what Windows reports while the
   card is missing.
4. While attached, the firmware reads the flag again whenever the bus has been idle for 3 ms
   and at every bus reset. If the flag is clear it releases the bus and goes back to the wait in
   step 2. While audio is streaming it never reads the flag.

## Measurement on the stock firmware

With the card attached and working, only its Windows device node was stopped; the controller,
hub and port stayed up. Windows' USB ETW providers (USBHUB3, UCX, USBXHCI) recorded:

| Time | Event |
|---|---|
| +0 ms | hub driver sends `CLEAR_FEATURE(PORT_ENABLE)` to port 3; port status before: `0x503` |
| +7.7 ms | port status `0x100`: powered, nothing connected. No `PORT_POWER` request anywhere |
| +31 s | still `0x100` after re-enumeration |
| +11 min | the device attaches again by itself |

A disabled port does not disconnect a device; the device has to release its pull-up. So the
firmware took the card off the bus on an idle port with power present (inferred from step 4
above: the flag read invalid). The start-up wait then gets through only when the flag happens to
read valid, which fits the observed delays of 9, 52, 160, 184 and 434 minutes.

Why the flag reads invalid on this board was not determined. No measurement was made on the
`USB_VBUS` net.

## The patch

Three edits in tile 1, 22 bytes, all inside or next to the wait loop:

| Address | Stock | Patched | Effect |
|---|---|---|---|
| `0x44172` | `ldw r0, sp[0x36]` | `ldc r0, 0` | power mode becomes 0 (bus-powered): no wait before attach, no polling when idle or at reset |
| `0x444F4` | `bf r0, 0x44598` | `bu 0x44508 ; nop` | every attach goes through the new block |
| `0x44508` | start of the wait loop | `mov r0,r8 ; mov r1,r10 ; ldc r2,0x50 ; ldc r3,6 ; bl 0x44BC4 ; bu 0x44598` | write PHY register `0x50` = 6, then continue on the stack's own bus-powered path |

Register `0x50`, value 6, sets "VBUS valid external select" and "VBUS valid". XMOS's newer
`lib_xud` does this write for xCORE-200 in bus-powered mode ("Remove requirement for VBUS in
bus-powered mode"); EVGA's older build has no such write. Without it the PHY itself would be
expected to hold the pull-up back.

The edited bytes are plain literals in the packed stream and are not the source of any later
back-reference, so the image is edited in place and keeps its length. The tile's checksum is
recomputed: CRC-32, polynomial `0xEDB88320`, start value `0xDEBB20E3`, result inverted, over a
word count followed by the section. In the file that is 26 changed bytes:

| File offset | Bytes | What |
|---|---|---|
| `0x153BC` | 2 | power mode load |
| `0x156D6` | 4 | branch into the new block |
| `0x156E6` | 16 | the new block |
| `0x16CE4` | 4 | tile 1 checksum |

Stock 0.32 SHA-256: `6303110bb43d30e678d1e4e2b856a771c8179c189f28817dc3955bf1ca66d030`
Patched SHA-256: `4c48057a5ec05abb962740d85b76b596a420c0d4e1f67a5da688d3284031e861`

Checked on files before flashing: `xflash --analyze` reports every checksum good; unpacking gives
tile 0 identical and tile 1 different in exactly the 22 intended bytes; `xobjdump` reads the new
instructions as intended; in `xsim`, with the PHY clock waits skipped by a harness, the stock
code loops in the wait and the patched code writes register `0x50`, then enables the pull-up.

## Flashing, and why the first attempt fails

The route is EVGA's own: `dfucons.exe download <file>` through the Thesycon driver.

A DFU session starts with a detach request and a bus reset. The stock firmware samples the flag
at that reset, finds it invalid and drops off the bus with nothing written. It remembers the DFU
request, though. On the tested card it sat in the wait for 32 minutes and then attached already
in DFU mode (27-byte configuration descriptor instead of 402). A download started 0.15 s after
its driver came up completed in 8 seconds; the card rebooted and was back on the bus 0.17 s
later. The tool automates exactly that: try, wait for the card to return, flash at once.

## Measurement on the patched firmware

| Check | Result |
|---|---|
| Port disabled 31 s | no port change; status `0x501` (connected, powered, high speed) |
| Two `PORT_RESET`s on restart | both answered, status `0x503`; device working 0.9 s later |
| Restart | device arrived 3.3 s after its controller started |
| Cold boot, PC off 3 minutes | 3.2 s after its controller |
| Second cold boot | 3.5 s |
| S3 sleep, 35 s | still attached after wake |

## Limits

- One card. One run of each check, plus ordinary use since.
- The hardware reason for the invalid flag is unknown and still present.
- The factory image on the card was never read; it is still stock. `dfucons revertfactory`, or
  flashing EVGA's 0.31 or 0.32, restores the original behaviour.
- Both images report version 0.32. Only behaviour tells them apart.

## Side findings

- The card restores its lighting at power-on from the last lighting command it received. EVGA's
  app sends one command with every field flagged. A command that flags only one field switches
  the lights at the moment but leaves the card dark at the next power-on.
- Lights and analogue outputs dead while S/PDIF still plays was, on the tested card, a poor
  contact at the card's SATA power plug.

## Sources

XMOS `lib_xud` (`XUD_Main.xc`) and `lib_xua`; XU216-512-TQ128 datasheet (pin table, USB PHY
register appendix); XTC Tools 15.3 (`xflash`, `xobjdump`, `xsim`).
