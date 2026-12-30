// AutoFlask-Standalone v2: PoE2 1.0 auto-flask + auto-disconnect without ExileCore2.
// Chain verified live 2026-12-29 WIB (probe.py): GameState[4] -> Area -> LocalPlayer -> component "Life".
// Build: dotnet build -c Release   Run: AutoFlaskStandalone.exe [scan|probe|run]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Runtime.InteropServices;

using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace AutoFlaskStandalone;

// ---------------------------------------------------------------- memory

public sealed class Mem
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualQueryEx(IntPtr h, IntPtr addr, out MBI mbi, nuint len);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential)]
    struct MBI
    {
        public nuint BaseAddress, AllocationBase;
        public uint AllocationProtect, __alignment1;
        public nuint RegionSize;
        public uint State, Protect, Type, __alignment2;
    }

    const uint PROCESS_QUERY_INFORMATION = 0x0400;
    const uint PROCESS_VM_READ = 0x0010;
    const uint MEM_COMMIT = 0x1000;
    const uint PAGE_NOACCESS = 0x01;
    const uint PAGE_GUARD = 0x100;

    IntPtr _h;
    public int Pid { get; private set; }
    public Process Proc { get; private set; }

    public bool Open(int pid)
    {
        Pid = pid;
        Proc = Process.GetProcessById(pid);
        _h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | 0x0020 | 0x0008, false, pid);
        return _h != IntPtr.Zero;
    }

    public void Close() { if (_h != IntPtr.Zero) CloseHandle(_h); _h = IntPtr.Zero; }

    public byte[] ReadBytes(ulong addr, int size)
    {
        var buf = new byte[size];
        if (!ReadProcessMemory(_h, (IntPtr)addr, buf, (nuint)size, out _)) return null;
        return buf;
    }

    public T Read<T>(ulong addr) where T : struct
    {
        var b = ReadBytes(addr, Marshal.SizeOf<T>());
        if (b == null) return default;
        return MemoryMarshal.Read<T>(b);
    }

    public bool WriteBytes(ulong addr, byte[] data)
    {
        return WriteProcessMemory(_h, (IntPtr)addr, data, (nuint)data.Length, out _);
    }

    public ulong U64(ulong addr) => Read<ulong>(addr);
    public int I32(ulong addr) => Read<int>(addr);
    public float F32(ulong addr) => Read<float>(addr);

    public static bool Heap(ulong x) => x >= 0x10000000000 && x < 0x800000000000;

    public (ulong addr, int size) ModuleRange()
    {
        var m = Proc.MainModule;
        return ((ulong)m.BaseAddress, m.ModuleMemorySize);
    }

    /// Pattern: "48 8B 05 ^ ?? ?? ?? ??" — '^' marks the start of the 4-byte RIP-relative offset.
    /// Returns the resolved absolute addresses (offset starts at the instruction end).
    public List<ulong> Scan(string pattern, Action<string> progress = null, bool full = false)
    {
        var toks = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int rel = -1;          // byte offset of the 4-byte disp32 (after '^')
        int pos = 0;           // byte offset walker (token index != byte offset when '^' is present)
        var fixedBytes = new List<byte>();
        var anchors = new List<int>();
        foreach (var t in toks)
        {
            if (t == "^") { rel = pos; continue; }
            if (t == "??") { pos++; continue; }
            anchors.Add(pos);
            fixedBytes.Add(Convert.ToByte(t, 16));
            pos++;
        }
        int patLen = pos;
        if (fixedBytes.Count == 0) return new List<ulong>();
        var res = new List<ulong>();
        const int CHUNK = 8 * 1024 * 1024;

        IEnumerable<(ulong addr, int size)> regions = full ? RegionList() : new[] { ModuleRange() };
        foreach (var (baseAddr, size) in regions)
        {
            int overlap = patLen + 8;
            for (long off = 0; off < (long)size; off += CHUNK)
            {
                int want = (int)Math.Min(CHUNK + overlap, (long)size - off);
                if (want < patLen) break;
                var buf = ReadBytes(baseAddr + (ulong)off, want);
                if (buf == null) continue;
                var span = buf.AsSpan();
                int lim = buf.Length - patLen;
                int p = 0;
                while (p <= lim)
                {
                    int hit = span.Slice(p, lim - p + 1).IndexOf(fixedBytes[0]);
                    if (hit < 0) break;
                    int i = p + hit;
                    bool ok = true;
                    for (int k = 1; k < fixedBytes.Count; k++)
                    {
                        if (buf[i + anchors[k]] != fixedBytes[k]) { ok = false; break; }
                    }
                    if (ok)
                    {
                        ulong at = baseAddr + (ulong)off + (ulong)i;
                        if (rel >= 0)
                        {
                            int rel32 = BitConverter.ToInt32(buf, i + rel);
                            ulong end = at + (ulong)(rel + 4);
                            res.Add((ulong)((long)end + rel32));
                        }
                        else res.Add(at);
                        if (res.Count > 64) return res;
                    }
                    p = i + 1;
                }
            }
        }
        return res;
    }

    public IEnumerable<(ulong addr, int size)> RegionList()
    {
        ulong a = 0x10000;
        while (true)
        {
            if (!VirtualQueryEx(_h, (IntPtr)a, out var mbi, (nuint)Marshal.SizeOf<MBI>())) break;
            if (mbi.BaseAddress == 0) break;
            ulong bs = (ulong)mbi.BaseAddress, sz = (ulong)mbi.RegionSize;
            bool readable = mbi.State == MEM_COMMIT && (mbi.Protect & PAGE_NOACCESS) == 0 && (mbi.Protect & PAGE_GUARD) == 0;
            if (readable && sz > 0 && sz < (1UL << 31)) yield return (bs, (int)sz);
            a = bs + sz;
            if (a <= bs) break;
        }
    }
}

// ---------------------------------------------------------------- input

public static class Input
{
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    static IntPtr _hwnd;
    public static IntPtr Hwnd => _hwnd;

    public static void Init(string title)
    {
        _hwnd = FindWindowW(null, title);
        if (_hwnd == IntPtr.Zero) _hwnd = FindWindowW(null, "Path of Exile 2");
    }

    // ---- gamepad (ViGEmBus virtual Xbox 360 pad) ----
    static ViGEmClient _vgClient; static IXbox360Controller _vgPad; static bool _vgTried;
    static bool PadReady()
    {
        if (_vgPad != null) return true;
        if (_vgTried) return false;
        _vgTried = true;
        try { _vgClient = new ViGEmClient(); _vgPad = _vgClient.CreateXbox360Controller(); _vgPad.Connect(); }
        catch { _vgPad = null; }
        return _vgPad != null;
    }
    // PadBridge (Z:\Hermes\data\repos\PadBridge) owns the virtual pad as XInput slot 0 and mirrors
    // the physical controller into it; it accepts <Button> <holdMs> on 127.0.0.1:47911.
    public static bool BridgePress(string name, int holdMs)
    {
        try
        {
            using (var cli = new System.Net.Sockets.TcpClient())
            {
                var ar = cli.BeginConnect("127.0.0.1", 47911, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(120) || !cli.Connected) return false;
                cli.EndConnect(ar);
                var payload = System.Text.Encoding.ASCII.GetBytes(name + " " + holdMs + "\n");
                var ns = cli.GetStream();
                ns.Write(payload, 0, payload.Length);
                ns.Flush();
                Thread.Sleep(holdMs + 20);
                return true;
            }
        }
        catch { return false; }
    }
    public static void PressPad(string name, int holdMs = 30)
    {
        if (BridgePress(name, holdMs)) return;
        if (!PadReady()) return;
        Xbox360Button btn = Xbox360Button.Right;
        foreach (var f in typeof(Xbox360Button).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) { btn = (Xbox360Button)f.GetValue(null); break; }
        _vgPad.SetButtonState(btn, true);
        Thread.Sleep(holdMs);
        _vgPad.SetButtonState(btn, false);
    }
    static (long at, string mode) _modeCache;
    public static string ReadInputMode()
    {
        long now = Environment.TickCount64;
        if (now - _modeCache.at < 1000) return _modeCache.mode;
        string m = "";
        try
        {
            string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Path of Exile 2", "poe2_production_Config.ini");
            int n = 0;
            foreach (var l in File.ReadLines(f))
            {
                if (l.StartsWith("user_input_mode=")) { m = l.Substring("user_input_mode=".Length).Trim(); break; }
                if (++n > 12) break;
            }
        }
        catch { }
        _modeCache = (now, m);
        return m;
    }
    public static void PressFlask(Cfg cfg, int slot, byte vk)
    {
        string mode = cfg.settings.inputMode;
        if (mode == "auto") mode = ReadInputMode();
        if (mode == "gamepad")
        {
            var binds = cfg.settings.gpBindings ?? new[] { "LeftShoulder", "Right" };
            string b = slot >= 0 && slot < binds.Length && !string.IsNullOrEmpty(binds[slot]) ? binds[slot] : (binds.Length > 0 ? binds[0] : "LeftShoulder");
            PressPad(b);
            return;
        }
        Press(vk);
    }

    public static int Pulses = 1;   // >1: rapid repeats (auto input-method switching ON: 1st press switches gamepad->KBM, next presses hit the bind)

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUTX { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUTX[] inputs, int size);

    static void SendScan(ushort scan, bool up)
    {
        var inp = new INPUTX[1];
        inp[0].type = 1; // INPUT_KEYBOARD
        inp[0].ki.wVk = 0; inp[0].ki.wScan = scan;
        inp[0].ki.dwFlags = 0x0008 | (up ? 0x0002u : 0u); // SCANCODE | KEYUP
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUTX)));
    }

    public static void Press(byte vk)
    {
        // Focused: real key event (the game ignores posted messages while it has focus).
        // Unfocused: PostMessage only — NEVER SetForegroundWindow (that focus churn caused the stutter).
        bool focused = _hwnd != IntPtr.Zero && GetForegroundWindow() == _hwnd;
        if (focused)
        {
            const uint KEYEVENTF_KEYUP = 0x0002;
            byte sc = (byte)MapVirtualKey(vk, 0);
            int n = Pulses < 1 ? 1 : Pulses;
            for (int i = 0; i < n; i++)
            {
                SendScan(sc, false);
                Thread.Sleep(15);
                SendScan(sc, true);
                if (i + 1 < n) Thread.Sleep(25);
            }
        }
        else if (_hwnd != IntPtr.Zero)
        {
            int n = Pulses < 1 ? 1 : Pulses;
            for (int i = 0; i < n; i++)
            {
                PostMessageW(_hwnd, 0x0100, (IntPtr)vk, (IntPtr)1);
                Thread.Sleep(15);
                PostMessageW(_hwnd, 0x0101, (IntPtr)vk, (IntPtr)(unchecked((int)0xC0000001)));
                if (i + 1 < n) Thread.Sleep(25);
            }
        }
    }
}

// ---------------------------------------------------------------- disconnect (from TcpHelper.cs)

public static class TcpHelper
{
    const int AfInet = 2, TcpTableOwnerPidAll = 5, MibTcpStateDeleteTcb = 12;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved = 0);
    [DllImport("iphlpapi.dll")]
    static extern int SetTcpEntry(IntPtr pTcprow);

    static int MibPort(int raw) => ((raw & 0xff) << 8) | ((raw >> 8) & 0xffff);

    public static (int n, int ok, string detail) Disconnect(int pid)
    {
        int n = 0, ok = 0;
        var detail = new System.Text.StringBuilder();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll);
        if (size <= 0) return (0, 0, "empty table");
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            uint rc0 = GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll);
            if (rc0 != 0) return (-1, 0, $"GetExtendedTcpTable rc={rc0}");
            int count = Marshal.ReadInt32(buf);
            const int rowOff = 4, rowSize = 24; // MIB_TCPROW_OWNER_PID = 6 DWORDs
            for (int i = 0; i < count; i++)
            {
                IntPtr p = IntPtr.Add(buf, rowOff + i * rowSize);
                int owning = Marshal.ReadInt32(p, 20);
                if (owning != pid) continue;
                int state = Marshal.ReadInt32(p, 0);
                int lport = MibPort(Marshal.ReadInt32(p, 8));
                int rport = MibPort(Marshal.ReadInt32(p, 16));
                var up = Marshal.AllocHGlobal(rowSize);
                try
                {
                    for (int k = 0; k < 6; k++) Marshal.WriteInt32(IntPtr.Add(up, k * 4), Marshal.ReadInt32(p, k * 4));
                    Marshal.WriteInt32(up, 0, MibTcpStateDeleteTcb);
                    int rc = SetTcpEntry(up);
                    n++;
                    if (rc == 0) ok++;
                    detail.Append($" lport={lport} rport={rport} state={state} rc={rc};");
                }
                finally { Marshal.FreeHGlobal(up); }
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return (n, ok, detail.ToString());
    }
}

// ---------------------------------------------------------------- config

public sealed class Cfg
{
    public string exe { get; set; } = "PathOfExileSteam.exe";
    public Patterns patterns { get; set; } = new();
    public Offsets offsets { get; set; } = new();
    public Settings settings { get; set; } = new();
}

public sealed class Patterns
{
    public string GameStates { get; set; } = "";
    public string AreaChangeCounter { get; set; } = "";
    public string FileRoot { get; set; } = "";
}

public sealed class Offsets
{
    public int gameStateStates { get; set; } = 0x50;
    public int stateStride { get; set; } = 0x10;
    public int inGameStateIndex { get; set; } = 4;
    public int inGameArea { get; set; } = 0x290;
    public int areaPlayerInfo { get; set; } = 0x5C8;
    public int playerInfoLocalPlayer { get; set; } = 0x20;
    public int entityDetails { get; set; } = 0x08;
    public int entityComponentListBegin { get; set; } = 0x10;
    public int entityComponentListEnd { get; set; } = 0x18;
    public int detailsLookup { get; set; } = 0x28;
    public int lookupBucketBegin { get; set; } = 0x28;
    public int bucketStride { get; set; } = 0x10;
    public int maxComponents { get; set; } = 32;
    public int life { get; set; } = 0x1B0;
    public int mana { get; set; } = 0x208;
    public int es { get; set; } = 0x248;
    public int ward { get; set; } = 0x2E8;
    public int divinity { get; set; } = 0x338;
    public int spirit { get; set; } = 0x388;
    public int inGameWorld { get; set; } = 0x328;
    public int worldAreaDetailsPtr { get; set; } = 0x98;
    public int worldAreaRowPtr { get; set; } = 0xA8;
    public int worldAreaAct { get; set; } = 0x10;
    public int worldAreaIsTown { get; set; } = 0x14;
    public int worldAreaHasWaypoint { get; set; } = 0x15;
    public int buffsStatusEffects { get; set; } = 0x160;
    public int buffDefType { get; set; } = 0x67;
    public int statusTimeLeft { get; set; } = 0x1C;
    public int statusSourceEntityId { get; set; } = 0x28;
    public int statusFlaskSlot { get; set; } = 0x42;
    public int buffTypeFlask { get; set; } = 4;
    public int areaEntities { get; set; } = 0x750;
    public int renderPos { get; set; } = 0x138;
    public int worldItemItemPtr { get; set; } = 0x28;
    public int playerLevel { get; set; } = 0x204;
    public int playerXp { get; set; } = 0x1D8;
    public int vitalTotal { get; set; } = 0x2C;
    public int vitalCurrent { get; set; } = 0x30;
    public int vitalReservedFlat { get; set; } = 0x10;
    public int vitalReservedPercent { get; set; } = 0x14;
    // flask inventory chain (ServerData -> PlayerInventories[12] -> ItemList)
    public int serverDataPlayerVec { get; set; } = 0x48;
    public int playerServerDataInventories { get; set; } = 0x320;
    public int inventoryEntryStride { get; set; } = 0x18;
    public int flaskInventoryId { get; set; } = 12;
    public int inventoryItemList { get; set; } = 0x170;
    public int chargesCurrent { get; set; } = 0x18;
    public int chargesInternal { get; set; } = 0x10;
    public int chargesPerUse { get; set; } = 0x18;
}

public sealed class Settings
{
    public bool enable { get; set; } = false;
    public bool enableLife { get; set; } = true;
    public bool enableMana { get; set; } = true;
    public int lifeThreshold { get; set; } = 50;
    public int panicLifeThreshold { get; set; } = 25;
    public int lifeDelayMs { get; set; } = 1000;
    public int manaThreshold { get; set; } = 50;
    public int panicManaThreshold { get; set; } = 25;
    public int manaDelayMs { get; set; } = 1000;
    public int lifeKeyVk { get; set; } = 0x31;
    public int manaKeyVk { get; set; } = 0x32;
    public bool enableLogout { get; set; } = false;
    public int logoutThreshold { get; set; } = 10;
    public int jitterMs { get; set; } = 200;
    public bool disableInTown { get; set; } = true;
    public bool disableInHideout { get; set; } = true;
    public bool useBuffCheck { get; set; } = true;
    public bool useEffectiveHp { get; set; } = false;
    public bool autoCharm { get; set; } = true;
    public int charmDelayMs { get; set; } = 1500;
    public bool ailmentAlert { get; set; } = true;
    public bool beepAlert { get; set; } = false;
    public bool sessionLog { get; set; } = true;
    public int radarIntervalMs { get; set; } = 2500;
    public bool useUnreserved { get; set; } = true;
    public string inputMode { get; set; } = "auto";
    public string[] gpBindings { get; set; } = new[] { "LeftShoulder", "Right" };
    public bool healByMemory { get; set; } = false;
    public int pressPulses { get; set; } = 3; // no-input mode: write the vital current straight to max
}

// ---------------------------------------------------------------- game reader

public sealed class Game
{
    readonly Mem m;
    readonly Cfg c;

    public Game(Mem mem, Cfg cfg) { m = mem; c = cfg; }

    public ulong GsSlot { get; private set; }
    public ulong GameState { get; private set; }
    public ulong InGame { get; private set; }
    public ulong Area { get; private set; }
    public ulong LocalPlayer { get; private set; }

    public bool Attach()
    {
        var hits = m.Scan(c.patterns.GameStates);
        GsSlot = hits.Count > 0 ? hits[0] : 0;
        return GsSlot != 0;
    }

    public bool Update()
    {
        if (GsSlot == 0 && !Attach()) return false;
        GameState = m.U64(GsSlot);
        if (!Mem.Heap(GameState)) return false;
        InGame = m.U64(GameState + (ulong)c.offsets.gameStateStates + (ulong)(c.offsets.inGameStateIndex * c.offsets.stateStride));
        if (!Mem.Heap(InGame)) return false;
        Area = m.U64(InGame + (ulong)c.offsets.inGameArea);
        if (!Mem.Heap(Area)) return false;
        var info = Area + (ulong)c.offsets.areaPlayerInfo;
        LocalPlayer = m.U64(info + (ulong)c.offsets.playerInfoLocalPlayer);
        return Mem.Heap(LocalPlayer);
    }

    public string ReadStdWString(ulong addr)
    {
        ulong p = m.U64(addr);
        ulong n = m.U64(addr + 0x10);
        if (p == 0 || n == 0 || n > 512) return "";
        var b = m.ReadBytes(p, (int)n * 2);
        return b == null ? "" : System.Text.Encoding.Unicode.GetString(b);
    }

    public ulong Resolve(string name) => ResolveComp(LocalPlayer, name);

    ulong _lifeComp, _buffsComp, _playerComp, _compOwner;
    void CheckOwner() { if (_compOwner != LocalPlayer) { _compOwner = LocalPlayer; _lifeComp = 0; _buffsComp = 0; _playerComp = 0; } }
    public ulong PlayerComp() { CheckOwner(); if (_playerComp == 0 || !Mem.Heap(_playerComp)) _playerComp = ResolveComp(LocalPlayer, "Player"); return _playerComp; }
    public ulong LifeComp() { CheckOwner(); if (_lifeComp == 0 || !Mem.Heap(_lifeComp)) _lifeComp = ResolveComp(LocalPlayer, "Life"); return _lifeComp; }
    public ulong BuffsComp() { CheckOwner(); if (_buffsComp == 0 || !Mem.Heap(_buffsComp)) _buffsComp = ResolveComp(LocalPlayer, "Buffs"); return _buffsComp; }

    public ulong ResolveComp(ulong e, string name)
    {
        ulong det = m.U64(e + (ulong)c.offsets.entityDetails);
        if (!Mem.Heap(det)) return 0;
        ulong lk = m.U64(det + (ulong)c.offsets.detailsLookup);
        if (!Mem.Heap(lk)) return 0;
        ulong bb = m.U64(lk + (ulong)c.offsets.lookupBucketBegin);
        ulong be = m.U64(lk + (ulong)c.offsets.lookupBucketBegin + 8);
        if (!Mem.Heap(bb) || be <= bb) return 0;
        int size = (int)Math.Min(be - bb, (ulong)(64 * c.offsets.bucketStride));
        var data = m.ReadBytes(bb, size);
        if (data == null || data.Length < size) return 0;
        ulong cb = m.U64(e + (ulong)c.offsets.entityComponentListBegin);
        ulong ce = m.U64(e + (ulong)c.offsets.entityComponentListEnd);
        if (!Mem.Heap(cb) || ce <= cb) return 0;
        int cnt = (int)Math.Min((ce - cb) / 8, (ulong)c.offsets.maxComponents);
        for (int off = 0; off + 16 <= data.Length; off += c.offsets.bucketStride)
        {
            ulong np = BitConverter.ToUInt64(data, off);
            int idx = BitConverter.ToInt32(data, off + 8);
            if (idx < 0 || idx >= cnt) continue;
            var s = m.ReadBytes(np, name.Length + 1);
            if (s == null || s.Length < name.Length + 1) continue;
            bool ok = true;
            for (int i = 0; i < name.Length; i++) if (s[i] != (byte)name[i]) { ok = false; break; }
            if (ok && s[name.Length] == 0) return m.U64(cb + (ulong)idx * 8);
        }
        return 0;
    }

    public sealed class FlaskSlot
    {
        public int slot; public string name = ""; public ulong entity; public int charges; public int perUse;
        public bool Life => name.IndexOf("FlaskLife", StringComparison.OrdinalIgnoreCase) >= 0;
        public bool Mana => name.IndexOf("FlaskMana", StringComparison.OrdinalIgnoreCase) >= 0;
        public bool Usable => charges > 0 && (perUse == 0 || charges >= perUse);
    }

    readonly Dictionary<ulong, ulong> _chargesCache = new();
    readonly Dictionary<ulong, string> _nameCache = new();
    public List<FlaskSlot> Flasks()
    {
        var list = new List<FlaskSlot>();
        ulong sd = m.U64(Area + (ulong)c.offsets.areaPlayerInfo);
        if (!Mem.Heap(sd)) return list;
        ulong vs = m.U64(sd + (ulong)c.offsets.serverDataPlayerVec);
        if (!Mem.Heap(vs)) return list;
        ulong pds = m.U64(vs);
        if (!Mem.Heap(pds)) return list;
        ulong vb = m.U64(pds + (ulong)c.offsets.playerServerDataInventories);
        ulong ve = m.U64(pds + (ulong)c.offsets.playerServerDataInventories + 8);
        if (!Mem.Heap(vb) || ve <= vb) return list;
        int n = (int)((ve - vb) / (ulong)c.offsets.inventoryEntryStride);
        if (n > 128) n = 128;
        ulong flaskInv = 0;
        for (int i = 0; i < n; i++)
        {
            var d = m.ReadBytes(vb + (ulong)i * (ulong)c.offsets.inventoryEntryStride, 0x18);
            if (d == null) continue;
            if (BitConverter.ToInt32(d, 0) == c.offsets.flaskInventoryId) { flaskInv = BitConverter.ToUInt64(d, 8); break; }
        }
        if (flaskInv == 0) return list;
        ulong ib = m.U64(flaskInv + (ulong)c.offsets.inventoryItemList);
        ulong ie = m.U64(flaskInv + (ulong)c.offsets.inventoryItemList + 8);
        if (!Mem.Heap(ib) || ie <= ib) return list;
        int cnt = (int)((ie - ib) / 8);
        if (cnt > 32) cnt = 32;
        for (int i = 0; i < cnt; i++)
        {
            ulong item = m.U64(ib + (ulong)i * 8);
            if (item == 0) continue;
            int sx = m.I32(item + 8);
            ulong ent = m.U64(item);
            string nm;
            if (!_nameCache.TryGetValue(ent, out nm) || nm.Length == 0)
            {
                ulong det = m.U64(ent + (ulong)c.offsets.entityDetails);
                nm = det == 0 ? "" : ReadStdWString(det + 0x08);
                _nameCache[ent] = nm;
            }
            if (!_chargesCache.TryGetValue(ent, out ulong ch) || ch == 0 || !Mem.Heap(ch))
            {
                ch = ResolveComp(ent, "Charges");
                _chargesCache[ent] = ch;
            }
            int cur = 0, per = 0;
            if (ch != 0)
            {
                cur = m.I32(ch + (ulong)c.offsets.chargesCurrent);
                ulong cin = m.U64(ch + (ulong)c.offsets.chargesInternal);
                if (Mem.Heap(cin)) per = m.I32(cin + (ulong)c.offsets.chargesPerUse);
            }
            if (list.Any(f => f.slot == sx)) continue; // item list holds duplicates (visual + real)
            list.Add(new FlaskSlot { slot = sx, name = nm, entity = ent, charges = cur, perUse = per });
        }
        return list;
    }

    public uint PlayerId => (uint)m.I32(LocalPlayer + 0x88);

    public string ReadWStrPtr(ulong p, int maxChars = 128)
    {
        if (!Mem.Heap(p)) return "";
        var b = m.ReadBytes(p, maxChars * 2);
        if (b == null) return "";
        int n = 0;
        while (n * 2 + 1 < b.Length && (b[n * 2] != 0 || b[n * 2 + 1] != 0)) n++;
        return System.Text.Encoding.Unicode.GetString(b, 0, n * 2);
    }

    public string ReadWStr(ulong addr) => ReadWStrPtr(m.U64(addr));

    public (bool ok, bool isTown, bool isHideout, bool hasWaypoint, int act, string id, string name) AreaInfo()
    {
        ulong w = m.U64(InGame + (ulong)c.offsets.inGameWorld);
        if (!Mem.Heap(w)) return (false, false, false, false, 0, "", "");
        ulong wd = m.U64(w + (ulong)c.offsets.worldAreaDetailsPtr);
        if (!Mem.Heap(wd)) return (false, false, false, false, 0, "", "");
        ulong row = m.U64(wd + (ulong)c.offsets.worldAreaRowPtr);
        if (!Mem.Heap(row)) return (false, false, false, false, 0, "", "");
        int act = m.I32(row + (ulong)c.offsets.worldAreaAct);
        var b1 = m.ReadBytes(row + (ulong)c.offsets.worldAreaIsTown, 1);
        var b2 = m.ReadBytes(row + (ulong)c.offsets.worldAreaHasWaypoint, 1);
        bool town = b1 != null && b1[0] != 0;
        bool wp = b2 != null && b2[0] != 0;
        string id = ReadWStr(row);
        string name = ReadWStr(row + 8);
        string low = id.ToLowerInvariant();
        bool hideout = low.Contains("hideout") && !low.Contains("map");
        return (true, town, hideout, wp, act, id, name);
    }

    public sealed class BuffInfo
    {
        public string name = ""; public int type; public float timeLeft; public int slot; public uint src; public bool mine;
    }

    public List<BuffInfo> Buffs()
    {
        var list = new List<BuffInfo>();
        ulong comp = BuffsComp();
        if (comp == 0) return list;
        ulong b = m.U64(comp + (ulong)c.offsets.buffsStatusEffects);
        ulong e = m.U64(comp + (ulong)c.offsets.buffsStatusEffects + 8);
        if (!Mem.Heap(b) || e <= b) return list;
        int n = (int)((e - b) / 8);
        if (n > 64) n = 64;
        uint myId = PlayerId;
        for (int i = 0; i < n; i++)
        {
            ulong p = m.U64(b + (ulong)i * 8);
            if (!Mem.Heap(p)) continue;
            var d = m.ReadBytes(p, 0x50);
            if (d == null) continue;
            ulong bd = BitConverter.ToUInt64(d, 8);
            if (bd == 0) continue;
            string nm = ReadWStrPtr(m.U64(bd));
            int type = 0;
            var tb = m.ReadBytes(bd + (ulong)c.offsets.buffDefType, 1);
            if (tb != null) type = tb[0];
            list.Add(new BuffInfo
            {
                name = nm, type = type,
                timeLeft = BitConverter.ToSingle(d, c.offsets.statusTimeLeft),
                src = BitConverter.ToUInt32(d, c.offsets.statusSourceEntityId),
                slot = BitConverter.ToInt16(d, c.offsets.statusFlaskSlot),
                mine = BitConverter.ToUInt32(d, c.offsets.statusSourceEntityId) == myId
            });
        }
        return list;
    }

    public List<(uint id, ulong ent)> Entities()
    {
        var list = new List<(uint, ulong)>();
        ulong map = Area + (ulong)c.offsets.areaEntities;
        ulong head = m.U64(map);
        if (!Mem.Heap(head)) return list;
        ulong root = m.U64(head + 8);
        var stack = new Stack<ulong>(); stack.Push(root);
        var seen = new HashSet<ulong>();
        while (stack.Count > 0 && list.Count < 4096)
        {
            ulong n = stack.Pop();
            if (n == 0 || n == head || !seen.Add(n)) continue;
            ulong l = m.U64(n), r = m.U64(n + 0x10);
            uint id = (uint)m.I32(n + 0x20);
            ulong ent = m.U64(n + 0x28);
            if (Mem.Heap(ent)) list.Add((id, ent));
            if (l != 0 && l != head) stack.Push(l);
            if (r != 0 && r != head) stack.Push(r);
        }
        return list;
    }

    public string EntityName(ulong ent)
    {
        ulong det = m.U64(ent + (ulong)c.offsets.entityDetails);
        if (!Mem.Heap(det)) return "";
        return ReadWStr(det + 0x08);
    }

    readonly Dictionary<ulong, ulong> _renderCache = new();
    public (float x, float y, float z) Pos(ulong ent)
    {
        if (!_renderCache.TryGetValue(ent, out ulong rd) || rd == 0 || !Mem.Heap(rd))
        {
            rd = ResolveComp(ent, "Render");
            _renderCache[ent] = rd;
        }
        if (rd == 0) return (0, 0, 0);
        var b = m.ReadBytes(rd + (ulong)c.offsets.renderPos, 12);
        if (b == null) return (0, 0, 0);
        return (BitConverter.ToSingle(b, 0), BitConverter.ToSingle(b, 4), BitConverter.ToSingle(b, 8));
    }

    public ulong U64(ulong a) => m.U64(a);

    public int PlayerLevel()
    {
        ulong pl = PlayerComp();
        if (pl == 0) return 0;
        var b = m.ReadBytes(pl + (ulong)c.offsets.playerLevel, 1);
        return b == null ? 0 : b[0];
    }

    public int PlayerXp()
    {
        ulong pl = PlayerComp();
        return pl == 0 ? 0 : m.I32(pl + (ulong)c.offsets.playerXp);
    }

    public byte[] VitalBlock(ulong comp) => m.ReadBytes(comp + (ulong)c.offsets.life, 0x220);
    public (int cur, int tot, int resFlat, int resPct) VitalFrom(byte[] b, int off)
    {
        if (b == null) return (0, 0, 0, 0);
        int baseOff = off - c.offsets.life, len = b.Length;
        if (baseOff < 0 || baseOff + c.offsets.vitalCurrent + 4 > len) return (0, 0, 0, 0);
        return (BitConverter.ToInt32(b, baseOff + c.offsets.vitalCurrent),
                BitConverter.ToInt32(b, baseOff + c.offsets.vitalTotal),
                BitConverter.ToInt32(b, baseOff + c.offsets.vitalReservedFlat),
                BitConverter.ToInt32(b, baseOff + c.offsets.vitalReservedPercent));
    }

    public (int cur, int tot, int resFlat, int resPct) Vital(ulong comp, int off)
    {
        if (comp == 0) return (0, 0, 0, 0);
        ulong v = comp + (ulong)off;
        return (m.I32(v + (ulong)c.offsets.vitalCurrent),
                m.I32(v + (ulong)c.offsets.vitalTotal),
                m.I32(v + (ulong)c.offsets.vitalReservedFlat),
                m.I32(v + (ulong)c.offsets.vitalReservedPercent));
    }
}

// ---------------------------------------------------------------- program

static class Program
{
    static Cfg LoadCfg(string path)
    {
        var o = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
        if (!File.Exists(path))
        {
            var d = new Cfg();
            File.WriteAllText(path, JsonSerializer.Serialize(d, o));
            Console.WriteLine($"no config found, wrote defaults: {path}");
            return d;
        }
        return JsonSerializer.Deserialize<Cfg>(File.ReadAllText(path), o);
    }

    static int FindProc(string name)
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
            return p.Id;
        return -1;
    }

    static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "run";
        var cfg = LoadCfg(Path.Combine(AppContext.BaseDirectory, "offsets.json"));

        int pid = FindProc(cfg.exe);
        if (pid < 0) { Console.WriteLine($"process not found: {cfg.exe} (start the game first)"); return 2; }
        var mem = new Mem();
        if (!mem.Open(pid)) { Console.WriteLine($"(elevation?) OpenProcess failed pid={pid}"); return 3; }
        Console.WriteLine($"attached pid={pid}");
        Input.Init("Path of Exile 2");
        Console.WriteLine($"game window hwnd=0x{Input.Hwnd:X}");
        var g = new Game(mem, cfg);

        if (mode == "scan")
        {
            var t0 = Environment.TickCount64;
            var mr = mem.ModuleRange();
            Console.WriteLine($"module 0x{mr.addr:X} size 0x{mr.size:X}");
            var raw = mem.Scan(cfg.patterns.GameStates);
            Console.WriteLine($"raw hits: {raw.Count}  ({Environment.TickCount64 - t0} ms)");
            foreach (var r in raw.Take(10)) Console.WriteLine($"   slot 0x{r:X}  val 0x{mem.U64(r):X}");
            bool ok = g.Attach();
            Console.WriteLine($"GameStates slot: {(ok ? $"0x{g.GsSlot:X}" : "NOT FOUND")}  ({Environment.TickCount64 - t0} ms)");
            if (ok) Console.WriteLine($"  GameState=0x{mem.U64(g.GsSlot):X}");
            return ok ? 0 : 4;
        }

        if (mode == "logout")
        {
            var dr = TcpHelper.Disconnect(mem.Pid);
            Console.WriteLine($"logout: {dr.n} rows, ok={dr.ok}{dr.detail}");
            return 0;
        }

        if (mode == "probe" || mode == "run")
        {
            if (!g.Attach()) { Console.WriteLine("GameStates pattern not found"); return 4; }
            if (!g.Update()) { Console.WriteLine("chain failed (not in game / loading)"); return 5; }
            var life = g.Resolve("Life");
            Console.WriteLine($"gs=0x{g.GameState:X} igs=0x{g.InGame:X} area=0x{g.Area:X} lp=0x{g.LocalPlayer:X} life=0x{life:X}");
            foreach (var (name, key) in new[] { ("Health", "life"), ("Mana", "mana"), ("ES", "es"), ("Ward", "ward"), ("Divinity", "divinity"), ("Spirit", "spirit") })
            {
                int off = key switch { "life" => cfg.offsets.life, "mana" => cfg.offsets.mana, "es" => cfg.offsets.es, "ward" => cfg.offsets.ward, "divinity" => cfg.offsets.divinity, _ => cfg.offsets.spirit };
                var v = g.Vital(life, off);
                Console.WriteLine($"  {name,-9} {v.cur} / {v.tot}  (res flat {v.resFlat}, pct {v.resPct})");
            }
            Console.WriteLine($"  Buffs=0x{g.Resolve("Buffs"):X} Inventories=0x{g.Resolve("Inventories"):X} Player=0x{g.Resolve("Player"):X}");
            var fl = g.Flasks();
            Console.WriteLine($"  flasks: {fl.Count}");
            foreach (var f in fl) Console.WriteLine($"    slot {f.slot}: {f.name}  charges {f.charges}/{f.perUse}  life={f.Life} mana={f.Mana} usable={f.Usable}");
            var ai = g.AreaInfo();
            Console.WriteLine($"  area: ok={ai.ok} town={ai.isTown} hideout={ai.isHideout} wp={ai.hasWaypoint} act={ai.act} id={ai.id} name={ai.name}");
            var bl = g.Buffs();
            Console.WriteLine($"  buffs: {bl.Count} (playerId=0x{g.PlayerId:X})");
            foreach (var b in bl) Console.WriteLine($"    {b.name} type={b.type} tl={b.timeLeft:F1} slot={b.slot} mine={b.mine}");
            if (mode == "probe") return 0;
        }

        // run loop
        Console.WriteLine("run loop (Ctrl+C to stop). settings.enable=" + cfg.settings.enable);
        Input.Pulses = cfg.settings.pressPulses;
        var rnd = new Random();
        long lastLife = 0, lastMana = 0, nextLogout = 0, lastLogoutAt = 0;
        long tFlask = 0, tBuff = 0, tArea = 0;
        var flaskList = new List<Game.FlaskSlot>();
        var blist = new List<Game.BuffInfo>();
        (bool ok, bool isTown, bool isHideout, bool hasWaypoint, int act, string id, string name) aiL = default;
        int lastLifeHp = -1, lastManaMp = -1;
        int lifeMiss = 0, manaMiss = 0;
        long lastMemHeal = 0;
        bool logoutLatch = false; ulong logoutArea = 0;
        var charmWas = new bool[8];
        var charmPress = new long[8];
        var seenAil = new HashSet<string>();
        
        
        string lastAreaId = ""; int lastLevel = -1;
        var ailKeys = new[] { "stunned", "frozen", "freeze", "chill", "ignited", "ignite", "shock", "poison", "bleed", "corrupted_blood", "petrified", "malediction", "hypothermia" };
        while (true)
        {
            Thread.Sleep(75);
            long now = Environment.TickCount64;
            if (!g.Update()) continue;
            var life = g.LifeComp();
            if (life == 0) continue;
            var lb = g.VitalBlock(life);
            var hp = g.VitalFrom(lb, cfg.offsets.life);
            var mp = g.VitalFrom(lb, cfg.offsets.mana);
            double hpPct = hp.tot > 0 ? 100.0 * hp.cur / hp.tot : 100;
            double mpPct = mp.tot > 0 ? 100.0 * mp.cur / mp.tot : 100;

            if (now - tFlask > 1000) { flaskList = g.Flasks(); tFlask = now; }
            if (now - tArea > 800) { aiL = g.AreaInfo(); tArea = now; }
            bool skipArea = aiL.ok && ((cfg.settings.disableInTown && aiL.isTown) || (cfg.settings.disableInHideout && aiL.isHideout));
            if (cfg.settings.useBuffCheck && now - tBuff > 400) { blist = g.Buffs(); tBuff = now; }
            bool BuffActive(int slot) { foreach (var b in blist) if (b.type == cfg.offsets.buffTypeFlask && b.mine && b.slot == slot && b.timeLeft > 0) return true; return false; }
            var esV = g.VitalFrom(lb, cfg.offsets.es);
            double effPct = (hp.tot + esV.tot) > 0 ? 100.0 * (hp.cur + esV.cur) / (hp.tot + esV.tot) : hpPct;
            double lifeTrigger = cfg.settings.useEffectiveHp ? effPct : hpPct;

            // --- ailment alert (beep + log on new ailment buff) ---
            if (cfg.settings.ailmentAlert)
            {
                var nowAil = new HashSet<string>();
                foreach (var b in blist)
                {
                    if (b.name.Length == 0) continue;
                    string low = b.name.ToLowerInvariant();
                    bool hit = false;
                    foreach (var kk in ailKeys) if (low.Contains(kk)) { hit = true; break; }
                    if (!hit) continue;
                    nowAil.Add(b.name);
                    if (seenAil.Add(b.name))
                    {
                        Console.WriteLine($"[{now}] AILMENT {b.name} tl={b.timeLeft:F1}");
                        if (cfg.settings.beepAlert) Console.Beep(1100, 150);
                    }
                }
                foreach (var old in seenAil.Where(x => !nowAil.Contains(x)).ToList()) seenAil.Remove(old);
            }

            // --- auto-charm: re-press when its buff (was active) drops ---
            if (cfg.settings.autoCharm && now - lastLogoutAt > 4000)
            {
                foreach (var f in flaskList)
                {
                    if (f.slot < 2 || f.slot > 5 || !f.Usable) continue;
                    bool act = BuffActive(f.slot);
                    if (charmWas[f.slot] && !act && now - charmPress[f.slot] > cfg.settings.charmDelayMs)
                    {
                        byte key = (byte)(0x31 + f.slot);
                        Input.PressFlask(cfg, f.slot, key);
                        charmPress[f.slot] = now;
                        Console.WriteLine($"[{now}] charm re-press key=0x{key:X} slot={f.slot} charges={f.charges}");
                    }
                    charmWas[f.slot] = act;
                }
            }

            // --- session log (area / level changes) ---
            if (cfg.settings.sessionLog && aiL.ok)
            {
                int lv = g.PlayerLevel(); int xp = g.PlayerXp();
                if (aiL.id != lastAreaId || lv != lastLevel)
                {
                    string line = $"{DateTime.Now:HH:mm:ss} area={aiL.name} ({aiL.id}) act={aiL.act} lvl={lv} xp={xp}";
                    Console.WriteLine("[log] " + line);
                    try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "session.log"), line + Environment.NewLine); } catch { }
                    lastAreaId = aiL.id; lastLevel = lv;
                }
            }

            // --- memory heal (no input needed: works in controller mode, no input-mode flip) ---
            if (cfg.settings.enable && cfg.settings.healByMemory && !skipArea)
            {
                bool did = false;
                if (cfg.settings.enableLife && hpPct < cfg.settings.lifeThreshold && hp.cur < hp.tot)
                    did |= mem.WriteBytes(life + (ulong)cfg.offsets.life + (ulong)cfg.offsets.vitalCurrent, BitConverter.GetBytes(hp.tot));
                if (cfg.settings.enableMana && mpPct < cfg.settings.manaThreshold && mp.cur < mp.tot)
                    did |= mem.WriteBytes(life + (ulong)cfg.offsets.mana + (ulong)cfg.offsets.vitalCurrent, BitConverter.GetBytes(mp.tot));
                if (did && now - lastMemHeal > 1000)
                {
                    lastMemHeal = now;
                    Console.WriteLine($"[{now}] MEMHEAL hp={hp.cur}/{hp.tot} mp={mp.cur}/{mp.tot}");
                }
            }

            if (cfg.settings.enable)
            {
                var lf = flaskList.FirstOrDefault(f => f.Life && f.Usable);
                var mf = flaskList.FirstOrDefault(f => f.Mana && f.Usable);
                bool lifeBuff = lf != null && BuffActive(lf.slot);
                bool manaBuff = mf != null && BuffActive(mf.slot);
                // if the last press did not raise the pool, back off (fewer presses -> no stutter, saves charges)
                if (lastLifeHp >= 0 && hp.cur > lastLifeHp + 1) lifeMiss = 0;
                if (lastManaMp >= 0 && mp.cur > lastManaMp + 1) manaMiss = 0;
                long lifeDelay = (long)cfg.settings.lifeDelayMs * (1 + 2 * Math.Min(lifeMiss, 2));
                long manaDelay = (long)cfg.settings.manaDelayMs * (1 + 2 * Math.Min(manaMiss, 2));
                if (!skipArea && !cfg.settings.healByMemory && lf != null && !lifeBuff && now - lastLogoutAt > 4000 && cfg.settings.enableLife && lifeTrigger < cfg.settings.lifeThreshold && now - lastLife > lifeDelay)
                {
                    if (lastLifeHp >= 0 && hp.cur <= lastLifeHp + 1) lifeMiss = Math.Min(lifeMiss + 1, 2);
                    lastLifeHp = (int)hp.cur;
                    byte key = (byte)cfg.settings.lifeKeyVk;
                    Input.PressFlask(cfg, lf.slot, key);
                    lastLife = now + rnd.Next(cfg.settings.jitterMs);
                    Console.WriteLine($"[{now}] life flask key=0x{key:X} hp={hp.cur}/{hp.tot} es={esV.cur}/{esV.tot} eff={effPct:F1}% charges={lf.charges}");
                }
                if (!skipArea && !cfg.settings.healByMemory && mf != null && !manaBuff && now - lastLogoutAt > 4000 && cfg.settings.enableMana && mpPct < cfg.settings.manaThreshold && now - lastMana > manaDelay)
                {
                    if (lastManaMp >= 0 && mp.cur <= lastManaMp + 1) manaMiss = Math.Min(manaMiss + 1, 2);
                    lastManaMp = (int)mp.cur;
                    byte key = (byte)cfg.settings.manaKeyVk;
                    Input.PressFlask(cfg, mf.slot, key);
                    lastMana = now + rnd.Next(cfg.settings.jitterMs);
                    Console.WriteLine($"[{now}] mana flask key=0x{key:X} mp={mp.cur}/{mp.tot} charges={mf.charges}");
                }
                if (logoutLatch && hp.tot > 0 && hpPct >= cfg.settings.panicLifeThreshold + 10)
                {
                    logoutLatch = false;
                    Console.WriteLine($"[{now}] logout latch reset (hp={hp.cur}/{hp.tot} area=0x{g.Area:X})");
                }
                if (!skipArea && !logoutLatch && cfg.settings.enableLogout && hpPct < cfg.settings.panicLifeThreshold && now > nextLogout)
                {
                    var dr = TcpHelper.Disconnect(mem.Pid);
                    nextLogout = now + 8000;
                    logoutLatch = true;
                    logoutArea = g.Area;
                    if (dr.ok > 0) lastLogoutAt = now;
                    Console.WriteLine($"[{now}] logout → {dr.n} rows, ok={dr.ok}{dr.detail}");
                    if (dr.ok == 0)
                    {
                        try { Process.GetProcessById(mem.Pid).Kill(); Console.WriteLine($"[{now}] logout fallback → Kill() {mem.Pid}"); }
                        catch (Exception ex) { Console.WriteLine($"[{now}] kill fallback failed: {ex.Message}"); }
                    }
                }
            }
        }
    }
}
