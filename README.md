# NuAudioVbusFix

An unofficial firmware fix for EVGA NU Audio sound cards that go missing from Windows after a
boot, restart or wake, and come back by themselves minutes or hours later.

**This is not an EVGA product. It was tested on one card. A firmware flash can leave a card
unusable. Read the whole page before you use it.**

## Is this your problem?

- After a boot, restart or resume the card's audio devices are absent. Device Manager shows the
  card's USB controller (ASMedia) working with nothing attached to it.
- Some time later, from minutes to several hours, the devices appear by themselves and then
  work normally until the next restart or sleep.
- Reinstalling drivers, other slots and other PCs make no difference.

If the card's lights and analogue outputs are dead while S/PDIF still works, that is a different
problem: re-seat the card's SATA power plug.

## What is wrong

The card is an XMOS USB audio chip behind a small USB host controller. EVGA built the firmware
in XMOS's "self-powered" mode. In that mode the firmware waits, with no timeout, for the chip's
VBUS-sense flag before it connects to USB, and it disconnects again whenever the bus goes quiet
and the flag reads invalid. On the tested card that flag reads invalid most of the time although
power is present, so the card connects only when the flag happens to read valid.

The patch changes 22 bytes of code in the USB half of the 0.32 firmware (plus that section's
4-byte checksum):

- the USB stack is started in bus-powered mode, so it never waits on or polls the flag;
- before each attach it sets the PHY's "VBUS valid" override, the same register write XMOS's
  newer USB library does in bus-powered mode.

Everything else is untouched: the audio half of the firmware, the USB descriptors and the
version number (the card still reports 0.32). Details are in
[docs/technical-notes.md](docs/technical-notes.md).

## Results on the tested card

| Check | Stock 0.32 | Patched 0.32 |
|---|---|---|
| USB port disabled for 30 s, then two bus resets | off the bus in 7.7 ms, back 11 minutes later | stayed connected, working 0.9 s after restart |
| Restart | missing for 9 to 434 minutes | attached about 3 s after its controller |
| Cold boot | missing for 9 to 434 minutes | attached about 3 s after its controller |
| Sleep and wake | sometimes lost the card | still attached |

One card, one evening of testing, several clean starts since. That is all the evidence there is.

How far the tool itself has been tested:

- `info`, `patch-file` and its refusals (wrong input file, wrong revision, no Administrator for
  `check`) were run on the test PC.
- `flash` was run for real on the test card when it already had the patched firmware: one
  attempt, 93,440 bytes in 10 seconds, card back on the bus at once.
- `check` was run on the test card with the patched firmware and ASMedia's controller driver: it
  reported the patched behaviour correctly, and the card then needed a PC restart (see above).
  It has not been run against stock firmware in this form.
- The wait-and-retry path from stock firmware was done with the script this tool was ported
  from, not yet with this .exe. `revert` shares its code path with `flash` but has not been run.

## What you need

- 64-bit Windows 10 or 11.
- **EVGA's NU Audio software installed** (version 0.2.1.14 was used). The tool takes three things
  from it: the stock 0.32 firmware file, EVGA's flashing tool `dfucons.exe`, and the driver.
  None of EVGA's files are included here.
- A card that reports firmware 0.32. Update with EVGA's software first if yours is older.

## How to use it

Open a Command Prompt in the folder with `NuAudioVbusFix.exe`.

1. Look first. This changes nothing:

   ```
   NuAudioVbusFix info
   ```

2. Close EVGA's NU Audio app from its tray icon and stop all playback. Then:

   ```
   NuAudioVbusFix flash
   ```

   The tool checks the stock image by SHA-256, applies the patch, checks the result by SHA-256,
   asks you to type `FLASH`, and starts EVGA's `dfucons.exe`.

3. **Expect the first attempt to fail.** Starting a flash session involves a USB reset, and the
   stock firmware usually drops off the bus right there, before anything is written. The tool
   then waits for the card to come back by itself and flashes it the moment it does. On the
   tested card that took 32 minutes; it can take hours. Leave the PC on and do not restart it.
   The tool keeps Windows from going to sleep while it waits.

4. When it reports success, restart the PC, then do a full shutdown and power-on, and check
   that the audio devices are there within seconds each time.

To go back to EVGA's firmware:

```
NuAudioVbusFix revert
```

To find out which behaviour a card has (the version number cannot tell you), from an
Administrator prompt:

```
NuAudioVbusFix check
```

`check` stops the card's Windows device for a few seconds with the port left powered. A patched
card stays connected. A stock card drops off the bus and may be gone for minutes to hours, so
only run it when that is acceptable.

**Expect to restart the PC after `check`.** EVGA's installer puts ASMedia's own driver on the
card's USB controller. With that driver the test PC did not start the card again after the
check, although the card had stayed on the bus; a scan for hardware changes did not help and a
restart did. With Microsoft's in-box USB driver on the controller the card resumed in under a
second. The tool tells you which case applies before it asks for confirmation.

Every run writes a log file next to where you started it.

## Risks

- **No way back over USB if it goes wrong.** XMOS's loader falls back to the factory image only
  when the upgrade image fails its checksum. An image that passes the checksum but does not
  attach to USB leaves no USB path to reflash. Recovery then needs an external SPI programmer
  on the card's IS25LP016D flash chip. If you own one, read the chip out before flashing.
- **Tested on one card.** Other board revisions or a different cause for the same symptom are
  possible. If your card's fault is something else, this will not help.
- **It hides a hardware weakness, it does not repair it.** Whatever makes the VBUS-sense input
  read invalid is still there; the firmware no longer looks at it.
- **EVGA's updater undoes it.** EVGA's 0.31 and 0.32 files are the stock firmware. Never accept
  a firmware update from EVGA's app on a patched card, and do not use
  `dfucons revertfactory`, unless you want the original behaviour back.

## Building

`build.cmd` compiles `src\Program.cs` with the C# compiler that ships with Windows
(.NET Framework 4.x). No SDK and no downloads.

`research\` holds the scripts that derived the patch from the stock image (unpacking, checksum
calculation, patch construction). They are not needed to use the tool.

## What is in this repository, and what is not

This repository contains only original code and documentation. It contains no EVGA, XMOS or
Thesycon firmware, drivers or tools. The patch is 26 byte values and their offsets, applied on
your PC to the firmware file from your own EVGA installation.

Not affiliated with or endorsed by EVGA, XMOS or Thesycon. Use at your own risk.

## Licence

MIT, see [LICENSE](LICENSE). The licence covers the code and documentation in this repository
only. It grants nothing in EVGA's firmware, driver or tools, which stay on your PC and are not
distributed here.
