// NuAudioVbusFix - patches the EVGA NU Audio card's 0.32 firmware so the card no longer waits on
// its VBUS-sense flag before attaching to USB, and flashes it with EVGA's own DFU tool.
//
// This program contains no EVGA, XMOS or Thesycon code or firmware. It reads the stock 0.32 image
// from the user's own EVGA NU Audio installation, changes 26 bytes, checks the result against a
// known SHA-256, and calls the dfucons.exe that EVGA's installer put on the PC.
//
// Builds with the C# 5 compiler that ships with Windows (.NET Framework 4.x csc.exe); see build.cmd.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

internal static class Program
{
    private const string ToolVersion = "0.1.0";
    private const string ApiGuid = "{10E4D453-88A7-4710-84E1-272CD253F517}";
    private const string HardwareFilter = "USB\\VID_3842&PID_3100";
    private const string StockImageName = "EVGA_Audio_XMOS_20200205_Ver0x032_DFU_IS25LP016D.bin";
    private const string ApiDllName = "EVGA_NU_AUDIOapi_x64.dll";

    private const string StockSha256 = "6303110bb43d30e678d1e4e2b856a771c8179c189f28817dc3955bf1ca66d030";
    private const string PatchedSha256 = "4c48057a5ec05abb962740d85b76b596a420c0d4e1f67a5da688d3284031e861";
    private const string DfuconsSha256 = "d3d1ebe74ea844c749fdbec33ee60da26be3e3cae5dff23f3d5772e6d99dd5c0";
    private const int ImageLength = 93440;

    // The whole patch: file offset, stock byte, new byte. 22 code bytes in the USB tile plus that
    // tile's 4-byte checksum. See docs\technical-notes.md for what the code bytes do.
    private static readonly int[] PatchOffsets =
    {
        0x153BC, 0x153BD,
        0x156D6, 0x156D7, 0x156D8, 0x156D9,
        0x156E6, 0x156E7, 0x156E8, 0x156E9, 0x156EA, 0x156EB, 0x156EC, 0x156ED,
        0x156EE, 0x156EF, 0x156F0, 0x156F1, 0x156F2, 0x156F3, 0x156F4, 0x156F5,
        0x16CE4, 0x16CE5, 0x16CE6, 0x16CE7
    };
    private static readonly byte[] PatchOld =
    {
        0x63, 0xC5,
        0x10, 0x0F, 0x01, 0x87,
        0x8C, 0x88, 0x0E, 0x96, 0x34, 0xA3, 0x0C, 0x19,
        0x84, 0x19, 0x8E, 0x19, 0x83, 0x1F, 0x0A, 0xA6,
        0x91, 0x4B, 0x29, 0xB4
    };
    private static readonly byte[] PatchNew =
    {
        0x00, 0x86,
        0x90, 0x37, 0xFF, 0x71,
        0x08, 0x19, 0x89, 0x19, 0x10, 0x0F, 0x09, 0x86,
        0x6C, 0x86, 0x85, 0x3D, 0x10, 0x0F, 0x00, 0x37,
        0x39, 0xE0, 0x08, 0xF4
    };

    private static StreamWriter _log;
    private static string _workDir;
    private static bool _assumeYes;

    // ---------------------------------------------------------------- entry point

    private static int Main(string[] args)
    {
        string command = "help";
        var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--yes") _assumeYes = true;
            else if (a.StartsWith("--") && i + 1 < args.Length) opt[a.Substring(2)] = args[++i];
            else if (a == "-h" || a == "/?" || a == "--help") command = "help";
            else command = a.ToLowerInvariant();
        }

        OpenLog();
        try
        {
            Say("NuAudioVbusFix " + ToolVersion + " - unofficial firmware fix for the EVGA NU Audio card");
            Say("");
            switch (command)
            {
                case "info": return CmdInfo(opt);
                case "patch-file": return CmdPatchFile(opt);
                case "flash": return CmdFlash(opt, false);
                case "revert": return CmdFlash(opt, true);
                case "check": return CmdCheck();
                default: PrintHelp(); return 0;
            }
        }
        catch (Exception ex)
        {
            Say("ERROR: " + ex.Message);
            return 1;
        }
        finally
        {
            CleanWorkDir();
            if (_log != null) _log.Dispose();
        }
    }

    private static void PrintHelp()
    {
        Say("Usage: NuAudioVbusFix <command> [options]");
        Say("");
        Say("  info         Show the card, the driver and the files this tool would use. Changes nothing.");
        Say("  patch-file   Build the patched image from your stock 0.32 image and save it. Does not flash.");
        Say("               --out <file>   where to save it (default: NU_Audio_0x032_vbusfix.bin)");
        Say("  flash        Build the patched image and flash it to the card.");
        Say("  revert       Flash EVGA's stock 0.32 image back.");
        Say("  check        Test which behaviour the card has now (needs Administrator, see README).");
        Say("");
        Say("Options:");
        Say("  --evga-dir <dir>       EVGA NU Audio app folder (holds dfucons.exe and Firmware\\)");
        Say("  --stock-image <file>   EVGA's 0.32 firmware file, if it is somewhere else");
        Say("  --attempts <n>         flash attempts before giving up (default 8)");
        Say("  --hours <n>            give up waiting for the card after this long (default 12)");
        Say("  --yes                  do not ask for confirmation");
        Say("");
        Say("Read the README first. A firmware flash can leave the card unusable.");
    }

    // ---------------------------------------------------------------- commands

    private static int CmdInfo(Dictionary<string, string> opt)
    {
        Paths p = FindPaths(opt, false);
        Say("EVGA app folder : " + (p.EvgaDir ?? "(not found)"));
        Say("dfucons.exe     : " + Describe(p.Dfucons, DfuconsSha256));
        Say("stock 0.32 image: " + Describe(p.StockImage, StockSha256));
        Say("driver API DLL  : " + (p.ApiDll ?? "(not found)") + (p.ApiRegistered ? "  (registered)" : "  (not registered; will use a private copy)"));
        Say("");
        if (p.Dfucons == null || p.ApiDll == null)
        {
            Say("The EVGA NU Audio software (or at least its driver and dfucons.exe) is needed. Install it first.");
            return 2;
        }
        CardInfo c = QueryCard(p);
        Say(c.Raw.TrimEnd());
        Say("");
        if (!c.Found) { Say("No NU Audio card is on the bus right now."); return 3; }
        Say("Card: VID 0x" + c.Vid + " PID 0x" + c.Pid + " firmware revision 0x" + c.Rev + ", DFU " + (c.DfuSupported ? "supported" : "NOT supported") + ", mode " + c.Mode);
        Say("Windows device node started: " + (FindCard(true) != 0));
        Say("");
        Say("Note: the patched image reports the same revision (0x0032) as the stock one.");
        Say("Only the 'check' command can tell the two apart.");
        return 0;
    }

    private static int CmdPatchFile(Dictionary<string, string> opt)
    {
        Paths p = FindPaths(opt, true);
        byte[] patched = BuildPatchedImage(p.StockImage);
        string outFile = opt.ContainsKey("out") ? opt["out"] : "NU_Audio_0x032_vbusfix.bin";
        File.WriteAllBytes(outFile, patched);
        Say("Wrote " + Path.GetFullPath(outFile));
        Say("SHA-256 " + Sha256(patched) + " (matches the image this tool was tested with)");
        return 0;
    }

    private static int CmdFlash(Dictionary<string, string> opt, bool revert)
    {
        Paths p = FindPaths(opt, true);
        if (p.Dfucons == null || p.ApiDll == null) throw new InvalidOperationException("dfucons.exe or the driver API DLL was not found. Install the EVGA NU Audio software first.");
        int maxAttempts = opt.ContainsKey("attempts") ? int.Parse(opt["attempts"]) : 8;
        double hours = opt.ContainsKey("hours") ? double.Parse(opt["hours"]) : 12;

        byte[] image;
        if (revert)
        {
            image = File.ReadAllBytes(p.StockImage);
            if (Sha256(image) != StockSha256) throw new InvalidOperationException("The stock image does not have the expected SHA-256. Refusing to flash it.");
            Say("Image to flash: EVGA's stock 0.32 (the original behaviour, including the USB attach fault).");
        }
        else
        {
            image = BuildPatchedImage(p.StockImage);
            Say("Image to flash: patched 0.32, SHA-256 " + PatchedSha256);
        }

        string dfuSha = Sha256(File.ReadAllBytes(p.Dfucons));
        if (dfuSha != DfuconsSha256)
            Say("WARNING: dfucons.exe is not the version this tool was tested with (SHA-256 " + dfuSha + ").");

        CardInfo c = QueryCard(p);
        if (!c.Found)
            throw new InvalidOperationException("No NU Audio card is on the bus right now. Start again when its audio devices are present in Windows.");
        Say("Card: VID 0x" + c.Vid + " PID 0x" + c.Pid + " firmware revision 0x" + c.Rev + ", DFU " + (c.DfuSupported ? "supported" : "NOT supported") + ", mode " + c.Mode);
        if (!string.Equals(c.Vid, "3842", StringComparison.OrdinalIgnoreCase) || !string.Equals(c.Pid, "3100", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This is not an EVGA NU Audio card (expected VID 3842, PID 3100).");
        if (!string.Equals(c.Rev, "0032", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The card reports firmware revision 0x" + c.Rev + ". This tool only supports 0x0032. Update to 0.32 with EVGA's software first.");
        if (!c.DfuSupported) throw new InvalidOperationException("The driver reports that this card does not support DFU.");

        Say("");
        if (!revert)
        {
            Say("READ THIS BEFORE YOU CONTINUE");
            Say(" * This is an unofficial firmware change. It was tested on ONE card. No warranty of any kind.");
            Say(" * If the flashed image does not attach to USB, the card cannot be reflashed over USB.");
            Say("   Recovery then needs an external SPI programmer on the card's flash chip.");
            Say(" * With the stock firmware the first attempt usually knocks the card off the bus before");
            Say("   anything is written. That is the fault itself. This tool then waits for the card to come");
            Say("   back (minutes to hours) and flashes it the moment it does. Leave the PC on meanwhile.");
            Say(" * The card will be unavailable for audio until the flash has succeeded.");
        }
        else
        {
            Say("This puts EVGA's original 0.32 firmware back. The USB attach fault will return.");
        }
        foreach (Process pr in Process.GetProcessesByName("NUA"))
        {
            Say(" * EVGA's NU Audio app is running (pid " + pr.Id + "). Close it from its tray icon and stop any playback first.");
            break;
        }
        Say("");
        if (!Confirm(revert ? "REVERT" : "FLASH")) { Say("Cancelled. Nothing was sent to the card."); return 4; }

        string imageName = revert ? "nuaudio_stock.bin" : "nuaudio_vbusfix.bin";
        string work = WorkDir();
        File.WriteAllBytes(Path.Combine(work, imageName), image);

        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
        DateTime deadline = DateTime.Now.AddHours(hours);
        bool success = false;
        int attempt = 0;
        try
        {
            while (attempt < maxAttempts && DateTime.Now < deadline && !success)
            {
                if (FindCard(true) == 0)
                {
                    Say("");
                    Say(Stamp() + " The card is off the bus. Waiting for it to come back by itself.");
                    Say("          This can take minutes to hours. Leave the PC on; do not restart or shut down.");
                    DateTime lastNote = DateTime.Now;
                    while (FindCard(true) == 0)
                    {
                        if (DateTime.Now >= deadline) break;
                        Thread.Sleep(50);
                        if ((DateTime.Now - lastNote).TotalMinutes >= 10) { lastNote = DateTime.Now; Say(Stamp() + " still waiting for the card ..."); }
                    }
                    if (FindCard(true) == 0) { Say(Stamp() + " Time limit reached with the card still absent."); break; }
                    Say(Stamp() + " The card is back. Flashing at once.");
                    Thread.Sleep(150);
                }

                attempt++;
                Say("");
                Say(Stamp() + " Attempt " + attempt + " of " + maxAttempts + ": dfucons download");
                bool sawAbsent;
                string output;
                int exit = RunDfucons(p, "download " + imageName, true, out output, out sawAbsent);
                success = exit == 0 && output.IndexOf("Firmware download succeeded", StringComparison.OrdinalIgnoreCase) >= 0;
                if (success) break;
                foreach (string line in LastLines(output, 4)) Say("    | " + line);

                // give Windows a moment to notice whether the card is still there
                for (int i = 0; i < 30 && !sawAbsent; i++) { Thread.Sleep(100); if (FindCard(true) == 0) sawAbsent = true; }
                if (!sawAbsent)
                {
                    Say("");
                    Say("The attempt failed while the card stayed on the bus, so this is not the usual drop-off.");
                    Say("Stopping here. Close the EVGA app, stop all playback, and try again; if it repeats,");
                    Say("run this tool from an Administrator prompt.");
                    return 5;
                }
                Say(Stamp() + " The card left the bus during the attempt; nothing was written (0 bytes) unless the lines above say otherwise.");
            }
        }
        finally
        {
            SetThreadExecutionState(ES_CONTINUOUS);
        }

        Say("");
        if (!success)
        {
            Say("The image was NOT flashed (" + attempt + " attempt(s)). The card still has its previous firmware.");
            Say("You can run the same command again; nothing is half-written when the card drops at the start.");
            return 6;
        }

        Say(Stamp() + " Firmware download succeeded. Waiting for the card to restart ...");
        DateTime until = DateTime.Now.AddMinutes(2);
        while (DateTime.Now < until && FindCard(true) == 0) Thread.Sleep(100);
        if (FindCard(true) == 0)
        {
            Say("The card has not come back yet. The image is written. Shut the PC down completely,");
            Say("wait 30 seconds, and power it on again.");
            return revert ? 0 : 7;
        }
        Thread.Sleep(3000);
        CardInfo after = QueryCard(p);
        if (after.Found) Say("Card after the flash: firmware revision 0x" + after.Rev + ", mode " + after.Mode);
        Say("");
        if (!revert)
        {
            Say("Done. Next steps:");
            Say(" 1. Restart the PC, then do a full shutdown and power-on, and check that the card's audio");
            Say("    devices are there within seconds each time.");
            Say(" 2. Never accept a firmware update from EVGA's software: its 0.31 and 0.32 images are the");
            Say("    stock ones and bring the fault back.");
            Say(" 3. To return to stock at any time: NuAudioVbusFix revert");
        }
        else
        {
            Say("Done. The card is back on EVGA's stock 0.32 firmware.");
        }
        return 0;
    }

    private static int CmdCheck()
    {
        if (!IsAdministrator())
        {
            Say("'check' must be run from an Administrator prompt (it stops and restarts the card's device node).");
            return 8;
        }
        int dev = FindCard(true);
        if (dev == 0) { Say("No started NU Audio card found."); return 3; }
        Say("This test stops the card's Windows device for a few seconds with its USB port left powered,");
        Say("then starts it again.");
        Say(" * Patched firmware: the card stays on the bus and works again within a second or two.");
        Say(" * Stock firmware: the card drops off the bus at once and may stay away for minutes to HOURS.");
        Say("Close EVGA's NU Audio app and stop all playback first, or Windows will refuse to stop the device.");
        string hubService = ParentService(dev);
        if (!string.Equals(hubService, "USBHUB3", StringComparison.OrdinalIgnoreCase))
        {
            Say("");
            Say("NOTE: the card's USB controller on this PC uses a vendor hub driver ('" + hubService + "'), which is");
            Say("what EVGA's installer sets up. On the test PC that driver did NOT start the card again after");
            Say("this check, although the card had stayed on the bus: a PC RESTART was needed to get it back.");
            Say("Expect to restart the PC after this test.");
        }
        Say("");
        if (!Confirm("CHECK")) { Say("Cancelled."); return 4; }

        int vetoType = 0;
        var vetoName = new StringBuilder(520);
        int cr = CM_Query_And_Remove_SubTreeW(dev, ref vetoType, vetoName, 260, CM_REMOVE_UI_NOT_OK | CM_REMOVE_NO_RESTART);
        if (cr != 0)
        {
            Say("Windows refused to stop the device (code 0x" + cr.ToString("X") + ", veto type " + vetoType + " '" + vetoName + "').");
            Say("Something has the card open: close EVGA's NU Audio app and any program playing or recording, then retry.");
            Say("Nothing was changed.");
            return 9;
        }
        Say(Stamp() + " Device stopped. Watching for 6 seconds ...");
        bool stayed = true;
        DateTime t0 = DateTime.Now;
        while ((DateTime.Now - t0).TotalSeconds < 6)
        {
            Thread.Sleep(100);
            if (FindCard(false) == 0) { stayed = false; Say(Stamp() + " The card left the bus " + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + " s after the stop."); break; }
        }

        if (stayed)
        {
            int node = FindCard(false);
            int a = CM_Setup_DevNode(node, CM_SETUP_DEVNODE_RESET);
            int b = CM_Setup_DevNode(node, CM_SETUP_DEVNODE_READY);
            int parent = 0;
            CM_Get_Parent(ref parent, node, 0);
            int c = CM_Reenumerate_DevNode(parent, 0);
            Log("restart: reset 0x" + a.ToString("X") + " ready 0x" + b.ToString("X") + " re-enumerate 0x" + c.ToString("X"));
            DateTime until = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < until && FindCard(true) == 0) Thread.Sleep(100);
            bool started = FindCard(true) != 0;
            Say("");
            Say("RESULT: the card STAYED on the bus while its port was quiet. This is the PATCHED behaviour.");
            Say(started ? "The device is running again." : "Windows has not started the device again. Restart the PC to get the card back (a scan for hardware changes was not enough on the test PC).");
            return started ? 0 : 10;
        }

        Say("");
        Say("RESULT: the card took itself off the bus. This is the STOCK behaviour (the fault).");
        Say("It will come back by itself, usually within minutes to hours, or after a full power-off and power-on.");
        return 11;
    }

    // ---------------------------------------------------------------- patching

    private static byte[] BuildPatchedImage(string stockPath)
    {
        byte[] img = File.ReadAllBytes(stockPath);
        string sha = Sha256(img);
        if (img.Length != ImageLength || sha != StockSha256)
            throw new InvalidOperationException("'" + stockPath + "' is not EVGA's stock 0.32 image (SHA-256 " + sha + "). Refusing to patch it.");
        for (int i = 0; i < PatchOffsets.Length; i++)
        {
            if (img[PatchOffsets[i]] != PatchOld[i]) throw new InvalidOperationException("Unexpected byte at offset 0x" + PatchOffsets[i].ToString("X") + ".");
            img[PatchOffsets[i]] = PatchNew[i];
        }
        string outSha = Sha256(img);
        if (outSha != PatchedSha256) throw new InvalidOperationException("The patched image has the wrong SHA-256 (" + outSha + "). Nothing was flashed.");
        Say("Stock 0.32 image verified, 26 bytes patched, result verified by SHA-256.");
        return img;
    }

    // ---------------------------------------------------------------- finding EVGA's files

    private sealed class Paths
    {
        public string EvgaDir, Dfucons, StockImage, ApiDll;
        public bool ApiRegistered;
    }

    private static Paths FindPaths(Dictionary<string, string> opt, bool needStock)
    {
        var p = new Paths();
        var dirs = new List<string>();
        if (opt.ContainsKey("evga-dir")) dirs.Add(opt["evga-dir"]);
        string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        string pf = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetEnvironmentVariable("ProgramFiles");
        if (pf86 != null) dirs.Add(Path.Combine(pf86, "EVGA", "NU Audio Card"));
        if (pf != null) dirs.Add(Path.Combine(pf, "EVGA", "NU Audio Card"));
        foreach (string d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            if (p.EvgaDir == null) p.EvgaDir = d;
            string dfu = Path.Combine(d, "dfucons.exe");
            if (p.Dfucons == null && File.Exists(dfu)) p.Dfucons = dfu;
            string img = Path.Combine(d, "Firmware", StockImageName);
            if (p.StockImage == null && File.Exists(img)) p.StockImage = img;
        }
        if (opt.ContainsKey("stock-image")) p.StockImage = opt["stock-image"];
        if (opt.ContainsKey("dfucons")) p.Dfucons = opt["dfucons"];

        try
        {
            using (RegistryKey k = Registry.ClassesRoot.OpenSubKey("CLSID\\" + ApiGuid + "\\InprocServer32"))
            {
                string reg = k == null ? null : k.GetValue(null) as string;
                if (reg != null && File.Exists(reg)) { p.ApiDll = reg; p.ApiRegistered = true; }
            }
        }
        catch (Exception) { }
        if (p.ApiDll == null && pf != null)
        {
            string fallback = Path.Combine(pf, "EVGA", "NU Audio Driver", "W10_x64", ApiDllName);
            if (File.Exists(fallback)) p.ApiDll = fallback;
        }

        if (needStock && (p.StockImage == null || !File.Exists(p.StockImage)))
            throw new InvalidOperationException("EVGA's stock 0.32 firmware file (" + StockImageName + ") was not found. Install the EVGA NU Audio software, or pass --stock-image <file>.");
        return p;
    }

    private static string Describe(string file, string expectedSha)
    {
        if (file == null || !File.Exists(file)) return "(not found)";
        string sha = Sha256(File.ReadAllBytes(file));
        return file + (sha == expectedSha ? "  (hash OK)" : "  (DIFFERENT from the tested file, SHA-256 " + sha + ")");
    }

    // ---------------------------------------------------------------- dfucons

    private sealed class CardInfo
    {
        public bool Found, DfuSupported;
        public string Vid = "", Pid = "", Rev = "", Mode = "", Raw = "";
    }

    private static CardInfo QueryCard(Paths p)
    {
        var c = new CardInfo();
        bool unused;
        string output;
        RunDfucons(p, "info", false, out output, out unused);
        c.Raw = output;
        foreach (string line in output.Split('\n'))
        {
            Match m = Regex.Match(line.Trim(), @"^\d+\s+0x([0-9A-Fa-f]{4})\s+0x([0-9A-Fa-f]{4})\s+0x([0-9A-Fa-f]{4})\s+(.*)$");
            if (!m.Success) continue;
            string[] tail = m.Groups[4].Value.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tail.Length < 2) continue;
            c.Found = true;
            c.Vid = m.Groups[1].Value; c.Pid = m.Groups[2].Value; c.Rev = m.Groups[3].Value;
            c.Mode = tail[tail.Length - 1];
            c.DfuSupported = string.Equals(tail[tail.Length - 2], "yes", StringComparison.OrdinalIgnoreCase);
            break;
        }
        return c;
    }

    /// <summary>
    /// Runs EVGA's dfucons.exe in a private working folder. With the driver's API DLL registered
    /// (a normal EVGA install) it is called with -g{GUID}; otherwise the tool and the DLL are copied
    /// side by side under the name dfucons looks for.
    /// </summary>
    private static int RunDfucons(Paths p, string arguments, bool showProgress, out string output, out bool sawCardAbsent)
    {
        string work = WorkDir();
        string exe = p.Dfucons;
        string args = arguments;
        if (p.ApiRegistered)
        {
            args += " -g" + ApiGuid;
        }
        else
        {
            exe = Path.Combine(work, "dfucons.exe");
            if (!File.Exists(exe)) File.Copy(p.Dfucons, exe);
            string dll = Path.Combine(work, "tusbaudioapi.dll");
            if (!File.Exists(dll)) File.Copy(p.ApiDll, dll);
            string ini = Path.Combine(Path.GetDirectoryName(p.ApiDll), "custom.ini");
            string iniCopy = Path.Combine(work, "custom.ini");
            if (File.Exists(ini) && !File.Exists(iniCopy)) File.Copy(ini, iniCopy);
        }

        var psi = new ProcessStartInfo(exe, args);
        psi.WorkingDirectory = work;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        var sb = new StringBuilder();
        string lastShown = "";
        object gate = new object();
        Log("run: " + exe + " " + args);
        using (var proc = new Process())
        {
            proc.StartInfo = psi;
            DataReceivedEventHandler onData = delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (gate)
                {
                    foreach (string part in e.Data.Split('\r'))
                    {
                        string t = part.Trim();
                        if (t.Length == 0) continue;
                        sb.AppendLine(t);
                        if (showProgress && t != lastShown) { lastShown = t; Console.Write("\r    " + t.PadRight(70)); }
                    }
                }
            };
            proc.OutputDataReceived += onData;
            proc.ErrorDataReceived += onData;
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            sawCardAbsent = false;
            while (!proc.WaitForExit(200))
            {
                if (showProgress && FindCard(true) == 0) sawCardAbsent = true;
            }
            proc.WaitForExit();
            if (showProgress) Console.WriteLine();
            lock (gate) { output = sb.ToString(); }
            Log("exit code " + proc.ExitCode + (showProgress ? ", card seen absent: " + sawCardAbsent : ""));
            Log(output);
            return proc.ExitCode;
        }
    }

    private static IEnumerable<string> LastLines(string text, int count)
    {
        var lines = new List<string>();
        foreach (string l in text.Split('\n')) { string t = l.Trim(); if (t.Length > 0 && (lines.Count == 0 || lines[lines.Count - 1] != t)) lines.Add(t); }
        int start = Math.Max(0, lines.Count - count);
        return lines.GetRange(start, lines.Count - start);
    }

    // ---------------------------------------------------------------- Windows device tree

    private const int CM_GETIDLIST_FILTER_ENUMERATOR = 0x1;
    private const int CM_GETIDLIST_FILTER_PRESENT = 0x100;
    private const int CM_REMOVE_UI_NOT_OK = 0x1;
    private const int CM_REMOVE_NO_RESTART = 0x2;
    private const int CM_SETUP_DEVNODE_READY = 0x0;
    private const int CM_SETUP_DEVNODE_RESET = 0x4;
    private const int DN_STARTED = 0x8;
    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_List_SizeW(ref int len, string filter, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, int len, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Locate_DevNodeW(ref int devInst, string id, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_Status(ref int status, ref int problem, int devInst, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Query_And_Remove_SubTreeW(int devInst, ref int vetoType, StringBuilder vetoName, int nameLength, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Setup_DevNode(int devInst, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Get_Parent(ref int parent, int devInst, int flags);
    [DllImport("cfgmgr32.dll")] private static extern int CM_Reenumerate_DevNode(int devInst, int flags);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>
    /// Returns the device-tree handle of the NU Audio card's USB node, or 0. With requireStarted
    /// the node must also have its driver running; without it, any node that is physically
    /// present counts (a stopped device that is still on the bus).
    /// </summary>
    private static int FindCard(bool requireStarted)
    {
        int flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
        int len = 0;
        if (CM_Get_Device_ID_List_SizeW(ref len, HardwareFilter, flags) != 0 || len <= 1) return 0;
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW(HardwareFilter, buf, len, flags) != 0) return 0;
        foreach (string id in new string(buf).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int dev = 0;
            if (CM_Locate_DevNodeW(ref dev, id, 0) != 0) continue;
            if (!requireStarted) return dev;
            int status = 0, problem = 0;
            if (CM_Get_DevNode_Status(ref status, ref problem, dev, 0) != 0) continue;
            if ((status & DN_STARTED) != 0 && problem == 0) return dev;
        }
        return 0;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_DevNode_Registry_PropertyW(int devInst, int property, IntPtr regDataType, StringBuilder buffer, ref int length, int flags);
    private const int CM_DRP_SERVICE = 0x5;

    /// <summary>Name of the driver service of the device's parent (the hub it hangs on), or "".</summary>
    private static string ParentService(int devInst)
    {
        int parent = 0;
        if (CM_Get_Parent(ref parent, devInst, 0) != 0) return "";
        var sb = new StringBuilder(260);
        int len = sb.Capacity * 2;
        if (CM_Get_DevNode_Registry_PropertyW(parent, CM_DRP_SERVICE, IntPtr.Zero, sb, ref len, 0) != 0) return "";
        return sb.ToString();
    }

    // ---------------------------------------------------------------- small helpers

    private static bool IsAdministrator()
    {
        using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool Confirm(string word)
    {
        if (_assumeYes) return true;
        Console.Write("Type " + word + " and press Enter to continue, anything else to cancel: ");
        string answer = Console.ReadLine();
        Log("confirmation '" + word + "': " + answer);
        return string.Equals((answer ?? "").Trim(), word, StringComparison.Ordinal);
    }

    private static string Sha256(byte[] data)
    {
        using (SHA256 sha = SHA256.Create())
        {
            var sb = new StringBuilder();
            foreach (byte b in sha.ComputeHash(data)) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }

    private static string Stamp() { return DateTime.Now.ToString("HH:mm:ss"); }

    private static string WorkDir()
    {
        if (_workDir == null)
        {
            _workDir = Path.Combine(Path.GetTempPath(), "NuAudioVbusFix-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(_workDir);
        }
        return _workDir;
    }

    private static void CleanWorkDir()
    {
        try { if (_workDir != null && Directory.Exists(_workDir)) Directory.Delete(_workDir, true); }
        catch (Exception) { }
    }

    private static void OpenLog()
    {
        string name = "NuAudioVbusFix-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log";
        foreach (string dir in new[] { Environment.CurrentDirectory, Path.GetTempPath() })
        {
            try
            {
                _log = new StreamWriter(Path.Combine(dir, name), false, Encoding.UTF8);
                _log.AutoFlush = true;
                return;
            }
            catch (Exception) { }
        }
    }

    private static void Log(string text)
    {
        if (_log != null) _log.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + text);
    }

    private static void Say(string text)
    {
        Console.WriteLine(text);
        Log(text);
    }
}
