// PadBridge — let a physical controller and an injection client share one virtual Xbox 360 pad
// (the virtual pad must own XInput slot 0; PoE2 only reads slot 0).
//
// Usage:
//   PadBridge.exe           (start with physical pad DISCONNECTED so the virtual pad gets slot 0)
//   PadBridge.exe probe     (list XInput slots once)
//
// Injection API: TCP 127.0.0.1:47911, line "<Xbox360ButtonName> <holdMs>\n" e.g. "LeftShoulder 120\n"
//
// Loop: read every non-self XInput slot, merge with the injected button(s), push to the ViGEm pad.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets.Xbox360;

class PadBridge
{
    const int PORT = 47911;

    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct XINPUT_STATE { public uint dwPacketNumber; public XINPUT_GAMEPAD Gamepad; }

    [DllImport("xinput1_4.dll")]
    static extern int XInputGetState(int dwUserIndex, ref XINPUT_STATE pState);

    static bool ReadSlot(int slot, out XINPUT_STATE st)
    {
        st = new XINPUT_STATE();
        return XInputGetState(slot, ref st) == 0;
    }

    static readonly Dictionary<Xbox360Button, ushort> BitOf = new Dictionary<Xbox360Button, ushort>();
    static readonly List<Xbox360Button> AllButtons = new List<Xbox360Button>();

    static void InitButtonMap()
    {
        foreach (var f in typeof(Xbox360Button).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            var b = (Xbox360Button)f.GetValue(null);
            AllButtons.Add(b);
            ushort bit = 0;
            var name = f.Name;
            switch (name)
            {
                case "Up": bit = 0x0001; break;
                case "Down": bit = 0x0002; break;
                case "Left": bit = 0x0004; break;
                case "Right": bit = 0x0008; break;
                case "Start": bit = 0x0010; break;
                case "Back": bit = 0x0020; break;
                case "LeftThumb": bit = 0x0040; break;
                case "RightThumb": bit = 0x0080; break;
                case "LeftShoulder": bit = 0x0100; break;
                case "RightShoulder": bit = 0x0200; break;
                case "Guide": bit = 0x0400; break;
                case "A": bit = 0x1000; break;
                case "B": bit = 0x2000; break;
                case "X": bit = 0x4000; break;
                case "Y": bit = 0x8000; break;
            }
            BitOf[b] = bit;
        }
    }

    static ushort MaskOf(string name)
    {
        foreach (var kv in BitOf)
            if (string.Equals(kv.Key.ToString(), name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return 0;
    }

    class Injection
    {
        public ushort Mask;
        public DateTime Until;
    }

    static readonly List<Injection> Injections = new List<Injection>();
    static readonly object Lock = new object();

    static void StartServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, PORT);
        listener.Start();
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    var cli = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            using (cli)
                            using (var ns = cli.GetStream())
                            {
                                ns.ReadTimeout = 500;
                                var buf = new byte[128];
                                int n = ns.Read(buf, 0, buf.Length);
                                if (n > 0)
                                {
                                    var line = Encoding.ASCII.GetString(buf, 0, n).Trim();
                                    var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                                    if (parts.Length >= 1)
                                    {
                                        ushort mask = MaskOf(parts[0]);
                                        int hold = parts.Length > 1 ? int.Parse(parts[1]) : 80;
                                        if (mask != 0)
                                        {
                                            lock (Lock)
                                                Injections.Add(new Injection { Mask = mask, Until = DateTime.UtcNow.AddMilliseconds(hold) });
                                            Console.WriteLine($"[inject] {parts[0]} mask=0x{mask:X4} hold={hold}ms");
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    });
                }
                catch { }
            }
        }) { IsBackground = true };
        t.Start();
    }

    static void Main(string[] args)
    {
        InitButtonMap();

        if (args.Length > 0 && args[0] == "probe")
        {
            for (int i = 0; i < 4; i++)
            {
                bool on = ReadSlot(i, out var s);
                Console.WriteLine($"slot {i}: {(on ? $"ON lx={s.Gamepad.sThumbLX} ly={s.Gamepad.sThumbLY} b=0x{s.Gamepad.wButtons:X4}" : "-")}");
            }
            return;
        }

        // Record which slots are occupied (the physical pad, if any) BEFORE creating ours.
        var pre = new HashSet<int>();
        for (int i = 0; i < 4; i++) if (ReadSlot(i, out _)) pre.Add(i);
        Console.WriteLine("preexisting slots: " + (pre.Count == 0 ? "none" : string.Join(",", pre)));
        if (pre.Count > 0)
            Console.WriteLine("WARNING: physical pad already connected - virtual pad will not be slot 0 (PoE2 reads slot 0 only).");

        var client = new ViGEmClient();
        var pad = client.CreateXbox360Controller();
        pad.Connect();
        Console.WriteLine("virtual pad connected");

        // Identify self slot = a slot that is ON now and was not ON before (or the lowest free one we took)
        int selfSlot = -1;
        for (int i = 0; i < 4; i++)
            if (ReadSlot(i, out _) && !pre.Contains(i)) { selfSlot = i; break; }
        Console.WriteLine("self slot (virtual pad) = " + selfSlot);

        StartServer();
        Console.WriteLine($"injection server on 127.0.0.1:{PORT} — line: <ButtonName> <holdMs>");

        ushort lastButtons = 0;
        short lastLx = 0, lastLy = 0, lastRx = 0, lastRy = 0;
        byte lastLt = 0, lastRt = 0;

        while (true)
        {
            // merge all non-self connected slots
            bool any = false;
            ushort buttons = 0;
            short lx = 0, ly = 0, rx = 0, ry = 0;
            byte lt = 0, rt = 0;
            for (int i = 0; i < 4; i++)
            {
                if (i == selfSlot) continue;
                if (!ReadSlot(i, out var s)) continue;
                any = true;
                buttons |= s.Gamepad.wButtons;
                // take the slot with activity for the axes (use max abs)
                if (Math.Abs((int)s.Gamepad.sThumbLX) >= Math.Abs((int)lx)) lx = s.Gamepad.sThumbLX;
                if (Math.Abs((int)s.Gamepad.sThumbLY) >= Math.Abs((int)ly)) ly = s.Gamepad.sThumbLY;
                if (Math.Abs((int)s.Gamepad.sThumbRX) >= Math.Abs((int)rx)) rx = s.Gamepad.sThumbRX;
                if (Math.Abs((int)s.Gamepad.sThumbRY) >= Math.Abs((int)ry)) ry = s.Gamepad.sThumbRY;
                if (s.Gamepad.bLeftTrigger > lt) lt = s.Gamepad.bLeftTrigger;
                if (s.Gamepad.bRightTrigger > rt) rt = s.Gamepad.bRightTrigger;
            }

            lock (Lock)
            {
                var now = DateTime.UtcNow;
                Injections.RemoveAll(x => x.Until <= now);
                foreach (var inj in Injections) buttons |= inj.Mask;
            }

            if (buttons != lastButtons)
            {
                foreach (var b in AllButtons)
                {
                    ushort bit = BitOf[b];
                    if (bit == 0) continue;
                    bool nowOn = (buttons & bit) != 0;
                    bool wasOn = (lastButtons & bit) != 0;
                    if (nowOn != wasOn) pad.SetButtonState(b, nowOn);
                }
                lastButtons = buttons;
            }
            if (lx != lastLx) { pad.SetAxisValue(Xbox360Axis.LeftThumbX, lx); lastLx = lx; }
            if (ly != lastLy) { pad.SetAxisValue(Xbox360Axis.LeftThumbY, ly); lastLy = ly; }
            if (rx != lastRx) { pad.SetAxisValue(Xbox360Axis.RightThumbX, rx); lastRx = rx; }
            if (ry != lastRy) { pad.SetAxisValue(Xbox360Axis.RightThumbY, ry); lastRy = ry; }
            if (lt != lastLt) { pad.SetSliderValue(Xbox360Slider.LeftTrigger, lt); lastLt = lt; }
            if (rt != lastRt) { pad.SetSliderValue(Xbox360Slider.RightTrigger, rt); lastRt = rt; }

            Thread.Sleep(7);
        }
    }
}
