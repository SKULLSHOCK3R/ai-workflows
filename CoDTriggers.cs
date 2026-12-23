// CoDTriggers - DualSense adaptive triggers for the older Call of Duty games on PC, through DSX.
//
// One program for many games. Each game is a profile in the profiles folder beside the exe: which of the game's
// programs may be read (campaign and solo modes only), which must never be touched (multiplayer), and where in the
// game's memory the current weapon's class, fire type, aim-down-sights and ammo live. About 30 times a second the
// program READS those few values from the running game and sends DSX the matching trigger feel over UDP to
// 127.0.0.1 (DSX's published mod interface). It never writes to the game, injects nothing, changes no game file,
// and nothing leaves this PC. For World at War's and Black Ops' menus, a profile's controller bridge moves the
// mouse cursor with the right stick (World at War's also clicks and presses a few menu keys) with Windows'
// SendInput, only while that game's window is in front. No profile uses the full play bridge since 1.1.0.
//
// Safety rules built in (see the README):
//   * only a profile's allowed programs are read; its blocked (multiplayer) programs are refused outright;
//   * a profile whose game runs every mode from one program (Black Ops III, Infinite Warfare) stays off until a
//     campaign-only check is mapped and the profile is switched on;
//   * if a community client (Plutonium, IW4x, BOIII and the like) is running, nothing is read at all;
//   * a profile with unmapped memory fields is recognised but not read: triggers stay on the user's DSX profile.
//
// Build (Windows' own C# compiler, nothing to install):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize /platform:x64
//     /reference:System.Web.Extensions.dll /out:CoDTriggers.exe CoDTriggers.cs
//
// Run: CoDTriggers.exe [--list] [--test] [--try FEEL] [--watch SECONDS] [--selftest]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CoDTriggers
{
    static class Native
    {
        public const uint PROCESS_QUERY_INFORMATION = 0x0400, PROCESS_VM_READ = 0x0010;   // read rights only
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")]
        public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
        public delegate bool CtrlHandler(uint ctrlType);
        [DllImport("kernel32.dll")]
        public static extern bool SetConsoleCtrlHandler(CtrlHandler handler, bool add);
        [DllImport("psapi.dll", SetLastError = true)]
        static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, uint size, out uint needed, uint filter);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)]
        static extern uint GetModuleBaseNameW(IntPtr h, IntPtr mod, StringBuilder name, uint size);

        /// <summary>Every module loaded in the process, 32-bit ones included (LIST_MODULES_ALL; .NET's
        /// Process.Modules shows a 32-bit game only its exe and the WOW64 DLLs from this 64-bit program), or null
        /// when the list cannot be read. Needs only the read rights CoDTriggers opens games with.</summary>
        public static List<string> ModuleNames(IntPtr h)
        {
            var mods = new IntPtr[1024];
            uint needed;
            if (!EnumProcessModulesEx(h, mods, (uint)(mods.Length * IntPtr.Size), out needed, 3)) return null;
            int n = Math.Min(mods.Length, (int)(needed / IntPtr.Size));
            var names = new List<string>();
            var sb = new StringBuilder(260);
            for (int i = 0; i < n; i++)
            {
                sb.Length = 0;
                if (GetModuleBaseNameW(h, mods[i], sb, (uint)sb.Capacity) > 0) names.Add(sb.ToString());
            }
            return names;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XInputState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LX, LY, RX, RY;
    }

    static class XInput14 { [DllImport("xinput1_4.dll")] public static extern uint XInputGetState(uint i, ref XInputState s); }

    static class Pad
    {
        static bool missing = false;
        static readonly object padLock = new object();
        static readonly uint[] lastPacket = new uint[4];
        static readonly bool[] seen = new bool[4];
        static int active = -1;

        /// <summary>L2 0-255 from the pad in use (DSX's virtual controller), or -1.</summary>
        public static int LeftTrigger()
        {
            XInputState s;
            return State(out s) ? s.LeftTrigger : -1;
        }

        /// <summary>The state of the pad in use; false if none. More than one virtual pad can be connected (a game
        /// streaming host such as Sunshine leaves an idle one at slot 0), so the pad followed is the
        /// one whose input last changed, not simply the first connected.</summary>
        public static bool State(out XInputState state)
        {
            state = new XInputState();
            if (missing) return false;
            lock (padLock)
            {
                var states = new XInputState[4];
                var ok = new bool[4];
                int first = -1;
                for (uint i = 0; i < 4; i++)
                {
                    XInputState s = new XInputState();
                    uint r;
                    try { r = XInput14.XInputGetState(i, ref s); }
                    catch (DllNotFoundException) { missing = true; return false; }
                    if (r != 0) { seen[i] = false; continue; }
                    ok[i] = true; states[i] = s;
                    if (first < 0) first = (int)i;
                    // a pad's packet number moves only when its input changes; the first reading only sets the baseline
                    if (seen[i] && s.Packet != lastPacket[i]) active = (int)i;
                    lastPacket[i] = s.Packet; seen[i] = true;
                }
                if (active < 0 || !ok[active]) active = first;
                if (active < 0) return false;
                state = states[active];
                return true;
            }
        }
    }

    /// <summary>Follows which weapon a vehicle has selected by the pad button last pressed for it (the pad is only read).
    /// A press counts only once the game clock has been moving for a moment: B closing a pause menu is not B in play.</summary>
    class VehicleButtons
    {
        public int Type;
        public string Start;
        public Dictionary<string, string> Feels = new Dictionary<string, string>();
        string picked = null;
        ushort last = 0xFFFF;
        double lastClock = double.NaN;
        long changed = -100000, running = -100000;

        public static VehicleButtons FromJson(object o, string where)
        {
            var d = o as Dictionary<string, object>;
            object t, s, f;
            if (d == null || !d.TryGetValue("type", out t) || !d.TryGetValue("start", out s) || !d.TryGetValue("feels", out f) || !(f is Dictionary<string, object>))
                throw new Exception(where + " needs type, start and feels");
            var b = new VehicleButtons();
            b.Type = Convert.ToInt32(t); b.Start = Convert.ToString(s);
            var known = Logic.DefaultFeels();
            foreach (var kv in (Dictionary<string, object>)f)
            {
                string feel = kv.Value as string;
                if (Array.IndexOf(BridgeLayout.ButtonNames, kv.Key) < 0 || feel == null || !known.ContainsKey(feel)) throw new Exception(where + ".feels: pad buttons naming feels");
                b.Feels[kv.Key] = feel;
            }
            if (!b.Feels.ContainsKey(b.Start)) throw new Exception(where + ".start must be one of its feels' buttons");
            return b;
        }

        /// <summary>The feel of the selected weapon, or null when not in that vehicle (which forgets the selection).</summary>
        public string Update(bool inside, double clock, bool padRead, ushort buttons, long nowMs)
        {
            if (!double.IsNaN(clock) && clock != lastClock)
            {
                if (nowMs - changed > 250) running = nowMs;
                changed = nowMs; lastClock = clock;
            }
            ushort before = last;
            if (padRead) last = buttons;
            if (!inside) { picked = null; return null; }
            if (picked == null) picked = Start;
            if (padRead && nowMs - changed <= 250 && nowMs - running >= 300)
                foreach (string k in Feels.Keys)
                {
                    ushort bit = BridgeLayout.ButtonBits[Array.IndexOf(BridgeLayout.ButtonNames, k)];
                    if ((buttons & bit) != 0 && (before & bit) == 0) picked = k;
                }
            return Feels[picked];
        }
    }

    /// <summary>A game's controller bridge layout (profile "controller_bridge"): which key or mouse action each pad
    /// input becomes. For games that ignore gamepads; since 1.1.0 no profile uses a full layout (menus only).</summary>
    class BridgeLayout
    {
        public static readonly string[] ButtonNames = { "DPAD_UP", "DPAD_DOWN", "DPAD_LEFT", "DPAD_RIGHT", "START", "BACK", "LS", "RS", "LB", "RB", "A", "B", "X", "Y" };
        public static readonly ushort[] ButtonBits = { 0x1, 0x2, 0x4, 0x8, 0x10, 0x20, 0x40, 0x80, 0x100, 0x200, 0x1000, 0x2000, 0x4000, 0x8000 };
        public string[] Tap = new string[14], Hold = new string[14];
        // "menu_buttons": what each button sends while the profile's in_menu value reads non-zero (menus want
        // Enter and Escape, not the gameplay keys); null when the profile has none. No holds and no movement keys there.
        public string[] MenuTap = null;
        // "menu_only": the game reads the pad natively in play (World at War with its controller config), so the
        // bridge acts only while in_menu reads non-zero (cursor on the right stick, R2 clicks) and is silent otherwise
        public bool MenuOnly = false;
        public int HoldMs = 300, TriggerThreshold = 30;
        public string R2 = null, L2 = null;
        public string Up = null, Down = null, Left = null, Right = null;
        public double MoveThreshold = 0.35, LookSpeed = 1500, LookCurve = 1.8, LookDeadzone = 0.24;

        public static BridgeLayout FromJson(object o, string where)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) throw new Exception(where + " must be an object");
            var b = new BridgeLayout();
            object v;
            if (d.TryGetValue("buttons", out v) && v != null) Fill(v, b.Tap, where + ".buttons");
            if (d.TryGetValue("hold", out v) && v != null) Fill(v, b.Hold, where + ".hold");
            if (d.TryGetValue("menu_buttons", out v) && v != null) { b.MenuTap = new string[14]; Fill(v, b.MenuTap, where + ".menu_buttons"); }
            for (int i = 0; i < 14; i++)
                if (b.Hold[i] != null && b.Tap[i] == null) throw new Exception(where + ".hold." + ButtonNames[i] + " needs a tap action in buttons too");
            if (d.TryGetValue("menu_only", out v)) b.MenuOnly = Convert.ToBoolean(v);
            if (b.MenuOnly && b.MenuTap == null) throw new Exception(where + ".menu_only needs menu_buttons");
            if (d.TryGetValue("hold_ms", out v)) b.HoldMs = Convert.ToInt32(v);
            if (d.TryGetValue("trigger_threshold", out v)) b.TriggerThreshold = Convert.ToInt32(v);
            if (d.TryGetValue("r2", out v) && v != null) b.R2 = Output(v, where + ".r2");
            if (d.TryGetValue("l2", out v) && v != null) b.L2 = Output(v, where + ".l2");
            if (d.TryGetValue("left_stick", out v) && v != null)
            {
                var ls = v as Dictionary<string, object>;
                if (ls == null) throw new Exception(where + ".left_stick must be an object");
                if (ls.TryGetValue("up", out v)) b.Up = Output(v, where + ".left_stick.up");
                if (ls.TryGetValue("down", out v)) b.Down = Output(v, where + ".left_stick.down");
                if (ls.TryGetValue("left", out v)) b.Left = Output(v, where + ".left_stick.left");
                if (ls.TryGetValue("right", out v)) b.Right = Output(v, where + ".left_stick.right");
                if (ls.TryGetValue("threshold", out v)) b.MoveThreshold = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            if (d.TryGetValue("right_stick", out v) && v != null)
            {
                var rs = v as Dictionary<string, object>;
                if (rs == null) throw new Exception(where + ".right_stick must be an object");
                if (rs.TryGetValue("speed", out v)) b.LookSpeed = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (rs.TryGetValue("curve", out v)) b.LookCurve = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (rs.TryGetValue("deadzone", out v)) b.LookDeadzone = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            }
            if (b.HoldMs < 100 || b.HoldMs > 2000) throw new Exception(where + ".hold_ms must be 100 to 2000");
            if (b.TriggerThreshold < 1 || b.TriggerThreshold > 254) throw new Exception(where + ".trigger_threshold must be 1 to 254");
            if (b.MoveThreshold < 0.05 || b.MoveThreshold > 0.95) throw new Exception(where + ".left_stick.threshold must be 0.05 to 0.95");
            if (b.LookSpeed < 0 || b.LookSpeed > 20000 || b.LookCurve < 0.5 || b.LookCurve > 4 || b.LookDeadzone < 0 || b.LookDeadzone > 0.9)
                throw new Exception(where + ".right_stick needs speed 0-20000, curve 0.5-4 and deadzone 0-0.9");
            return b;
        }

        static void Fill(object v, string[] into, string where)
        {
            var m = v as Dictionary<string, object>;
            if (m == null) throw new Exception(where + " must be an object");
            foreach (var kv in m)
            {
                int i = Array.IndexOf(ButtonNames, kv.Key);
                if (i < 0) throw new Exception(where + ": unknown button \"" + kv.Key + "\" (use " + string.Join(", ", ButtonNames) + ")");
                into[i] = Output(kv.Value, where + "." + kv.Key);
            }
        }

        static string Output(object v, string where)
        {
            string s = Convert.ToString(v).Trim().ToUpperInvariant();
            if (!Keys.Known(s)) throw new Exception(where + ": \"" + v + "\" is not a key or mouse action this bridge knows");
            return s;
        }
    }

    /// <summary>Key and mouse output by name, sent with SendInput (keys as scan codes, as games read them).</summary>
    static class Keys
    {
        [StructLayout(LayoutKind.Sequential)]
        struct MouseInput { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct KeyInput { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)]
        struct Input
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public MouseInput mi;
            [FieldOffset(8)] public KeyInput ki;
        }
        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint n, Input[] inputs, int size);

        const uint KEY_SCANCODE = 0x8, KEY_UP = 0x2, KEY_EXTENDED = 0x1;
        const uint M_MOVE = 0x1, M_LDOWN = 0x2, M_LUP = 0x4, M_RDOWN = 0x8, M_RUP = 0x10, M_MDOWN = 0x20, M_MUP = 0x40, M_WHEEL = 0x800;
        static readonly Dictionary<string, ushort> Scan = new Dictionary<string, ushort>();
        public static bool Enabled = true;     // false in tests: nothing is sent

        static Keys()
        {
            string row1 = "QWERTYUIOP", row2 = "ASDFGHJKL", row3 = "ZXCVBNM";
            for (int i = 0; i < row1.Length; i++) Scan[row1[i].ToString()] = (ushort)(0x10 + i);
            for (int i = 0; i < row2.Length; i++) Scan[row2[i].ToString()] = (ushort)(0x1E + i);
            for (int i = 0; i < row3.Length; i++) Scan[row3[i].ToString()] = (ushort)(0x2C + i);
            for (int i = 1; i <= 9; i++) Scan[i.ToString()] = (ushort)(0x01 + i);
            Scan["0"] = 0x0B;
            for (int i = 1; i <= 10; i++) Scan["F" + i] = (ushort)(0x3A + i);
            Scan["F11"] = 0x57; Scan["F12"] = 0x58;
            Scan["ESCAPE"] = 0x01; Scan["TAB"] = 0x0F; Scan["ENTER"] = 0x1C; Scan["SPACE"] = 0x39; Scan["BACKSPACE"] = 0x0E;
            Scan["SHIFT"] = 0x2A; Scan["CTRL"] = 0x1D; Scan["ALT"] = 0x38;
            // arrow keys share scan codes with the number pad: sent with the extended-key flag
            Scan["UPARROW"] = 0x48; Scan["DOWNARROW"] = 0x50; Scan["LEFTARROW"] = 0x4B; Scan["RIGHTARROW"] = 0x4D;
        }

        static bool Extended(string name) { return name == "UPARROW" || name == "DOWNARROW" || name == "LEFTARROW" || name == "RIGHTARROW"; }

        public static bool Known(string name)
        {
            return Scan.ContainsKey(name) || name == "MOUSE1" || name == "MOUSE2" || name == "MOUSE3" || name == "WHEEL_UP" || name == "WHEEL_DOWN";
        }

        static void Send(Input i)
        {
            if (!Enabled) return;
            SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Input)));
        }

        /// <summary>Press (down) or release a named key or mouse button; a wheel notch is sent on press only.</summary>
        public static void Set(string name, bool down)
        {
            if (name == null) return;
            var i = new Input();
            ushort sc;
            if (Scan.TryGetValue(name, out sc))
            {
                i.type = 1;
                i.ki.scan = sc;
                i.ki.flags = KEY_SCANCODE | (down ? 0 : KEY_UP) | (Extended(name) ? KEY_EXTENDED : 0);
                Send(i);
                return;
            }
            i.type = 0;
            switch (name)
            {
                case "MOUSE1": i.mi.flags = down ? M_LDOWN : M_LUP; break;
                case "MOUSE2": i.mi.flags = down ? M_RDOWN : M_RUP; break;
                case "MOUSE3": i.mi.flags = down ? M_MDOWN : M_MUP; break;
                case "WHEEL_UP": if (!down) return; i.mi.flags = M_WHEEL; i.mi.data = 120; break;
                case "WHEEL_DOWN": if (!down) return; i.mi.flags = M_WHEEL; i.mi.data = unchecked((uint)-120); break;
                default: return;
            }
            Send(i);
        }

        public static void Move(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;
            var i = new Input();
            i.type = 0; i.mi.dx = dx; i.mi.dy = dy; i.mi.flags = M_MOVE;
            Send(i);
        }
    }

    /// <summary>Runs a game's controller bridge: about 250 times a second it reads the pad DSX presents (XInput) and,
    /// only while the attached game's own window is in front, presses that game's keys and mouse for it. Everything
    /// it holds down is released the moment the game loses focus, the pad disappears, or the bridge is stopped.</summary>
    class Bridge
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

        volatile BridgeLayout layout = null;
        volatile int targetPid = 0;
        volatile bool quit = false;
        readonly HashSet<string> down = new HashSet<string>();
        readonly long[] pressedAt = new long[14];
        readonly bool[] holding = new bool[14];
        ushort lastButtons = 0;
        double carryX = 0, carryY = 0;
        public volatile bool Active = false;     // true while it is pressing for the game (for messages and tests)
        public volatile bool Menu = false;       // set by the main loop from the profile's in_menu value
        public volatile bool SoftMenu = false;   // no weapon in hand but no real menu: gameplay keys plus Enter and arrows
        bool lastMenu = false;
        Thread thread = null;

        public void Target(BridgeLayout l, int pid) { layout = l; targetPid = pid; }
        public void Clear() { targetPid = 0; layout = null; }

        public void Start()
        {
            if (thread != null) return;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Start();
        }

        public void Stop()
        {
            quit = true;
            if (thread != null) thread.Join(500);
            lock (down) ReleaseAll();
        }

        void Loop()
        {
            timeBeginPeriod(1);
            var clock = Stopwatch.StartNew();
            double last = 0;
            try
            {
                while (!quit)
                {
                    double now = clock.Elapsed.TotalSeconds, dt = Math.Min(0.05, now - last);
                    last = now;
                    lock (down) Tick(dt, clock.ElapsedMilliseconds);
                    Thread.Sleep(4);
                }
            }
            finally { timeEndPeriod(1); lock (down) ReleaseAll(); }
        }

        public static bool GameInFront(int pid)
        {
            if (pid == 0) return false;
            int fg;
            GetWindowThreadProcessId(GetForegroundWindow(), out fg);
            return fg == pid;
        }

        void Tick(double dt, long ms)
        {
            BridgeLayout l = layout;
            XInputState s;
            if (l == null || !GameInFront(targetPid) || !Pad.State(out s))
            {
                if (Active) { ReleaseAll(); Active = false; }
                return;
            }
            Active = true;
            Apply(l, s, dt, ms);
        }

        /// <summary>One step of the mapping from a pad state (public for the self-test, with Keys.Enabled off).</summary>
        public void Apply(BridgeLayout l, XInputState s, double dt, long ms)
        {
            bool menu = Menu && l.MenuTap != null;
            if (menu != lastMenu)
            {
                // switching layouts: let go of everything first, and ignore buttons already down until released
                ReleaseAll();
                lastMenu = menu;
                lastButtons = s.Buttons;
            }
            if (menu)
            {
                for (int i = 0; i < 14; i++)
                {
                    bool now = (s.Buttons & BridgeLayout.ButtonBits[i]) != 0, was = (lastButtons & BridgeLayout.ButtonBits[i]) != 0;
                    if (l.MenuTap[i] != null && now != was) Press(l.MenuTap[i], now);
                }
                lastButtons = s.Buttons;
                Level(l.R2, s.RightTrigger > l.TriggerThreshold);
                Look(l, s, dt);
                return;
            }
            if (l.MenuOnly) { lastButtons = s.Buttons; return; }     // in play the game reads the pad itself
            for (int i = 0; i < 14; i++)
            {
                bool now = (s.Buttons & BridgeLayout.ButtonBits[i]) != 0, was = (lastButtons & BridgeLayout.ButtonBits[i]) != 0;
                // no weapon in hand (front-end screens, difficulty, scripted moments): the gameplay keys stay, and
                // the menu keys other than Escape go down with them, so those screens can still be used
                string extra = l.MenuTap != null ? l.MenuTap[i] : null;
                if (extra != null && extra != "ESCAPE" && now != was)
                {
                    if (now && SoftMenu) Press(extra, true);
                    else if (!now && down.Contains(extra)) Press(extra, false);
                }
                if (l.Tap[i] == null) continue;
                if (l.Hold[i] == null)
                {
                    if (now != was) Press(l.Tap[i], now);
                    continue;
                }
                // tap or hold: a short press sends the tap action on release; held past hold_ms, the hold action
                // goes down and stays down until the button is let go
                if (now && !was) { pressedAt[i] = ms; holding[i] = false; }
                else if (now && !holding[i] && ms - pressedAt[i] >= l.HoldMs) { holding[i] = true; Press(l.Hold[i], true); }
                else if (!now && was)
                {
                    if (holding[i]) { Press(l.Hold[i], false); holding[i] = false; }
                    else { Press(l.Tap[i], true); Press(l.Tap[i], false); }
                }
            }
            lastButtons = s.Buttons;
            Level(l.R2, s.RightTrigger > l.TriggerThreshold);
            Level(l.L2, s.LeftTrigger > l.TriggerThreshold);
            double lx = s.LX / 32767.0, ly = s.LY / 32767.0;
            Level(l.Up, ly > l.MoveThreshold);
            Level(l.Down, ly < -l.MoveThreshold);
            Level(l.Right, lx > l.MoveThreshold);
            Level(l.Left, lx < -l.MoveThreshold);
            Look(l, s, dt);
        }

        /// <summary>Right stick as mouse movement (look in game, the cursor in menus).</summary>
        void Look(BridgeLayout l, XInputState s, double dt)
        {
            double rx = s.RX / 32767.0, ry = s.RY / 32767.0, mag = Math.Sqrt(rx * rx + ry * ry);
            if (mag > l.LookDeadzone && l.LookSpeed > 0)
            {
                double scaled = Math.Min(1.0, (mag - l.LookDeadzone) / (1.0 - l.LookDeadzone));
                double speed = Math.Pow(scaled, l.LookCurve) * l.LookSpeed;
                carryX += rx / mag * speed * dt;
                carryY += -ry / mag * speed * dt;     // stick up is positive, screen up is negative
                int mx = (int)carryX, my = (int)carryY;
                carryX -= mx; carryY -= my;
                Keys.Move(mx, my);
            }
            else { carryX = 0; carryY = 0; }
        }

        void Level(string name, bool on)
        {
            if (name == null) return;
            if (on && !down.Contains(name)) Press(name, true);
            else if (!on && down.Contains(name)) Press(name, false);
        }

        void Press(string name, bool on)
        {
            Keys.Set(name, on);
            if (on && name != "WHEEL_UP" && name != "WHEEL_DOWN") down.Add(name); else down.Remove(name);
        }

        public int HeldCount { get { lock (down) return down.Count; } }
        public bool IsHeld(string name) { lock (down) return down.Contains(name); }

        void ReleaseAll()
        {
            foreach (string n in new List<string>(down)) Keys.Set(n, false);
            down.Clear();
            for (int i = 0; i < 14; i++) holding[i] = false;
            lastButtons = 0; carryX = 0; carryY = 0;
        }

        /// <summary>For the self-test: forget everything held without sending anything.</summary>
        public void ResetForTest() { lock (down) { down.Clear(); for (int i = 0; i < 14; i++) holding[i] = false; lastButtons = 0; } }
    }

    /// <summary>Where one value lives: a start address (main module + offset, or found from a code pattern), then a
    /// pointer chain, then the value itself.</summary>
    class Field
    {
        public long ModuleOffset = -1;           // start = main module base + this
        public int[] Pattern = null;             // or: start found from this code pattern (-1 = wildcard)
        public int OperandAt = 0;                // byte in the pattern holding the address (or displacement)
        public bool RipRelative = false;         // 64-bit: displacement from the end of the operand (+ RipEnd)
        public int RipEnd = 4;                   // bytes from the operand to the end of the instruction
        public long[] Chain = new long[0];       // offsets: each but the last is followed as a pointer
        public string Type = "i32";              // u8, i32 or f32
        // A table lookup: the start is an array; the entry is picked by another field's value (masked), so a
        // weapon's class can be read from the weapon definition table by the weapon in hand
        public string IndexField = null;
        public long IndexMask = -1;
        // i32 only: this reading means "nothing there" and is given as 0 (World at War: entity 1023, no gun manned)
        public bool HasNone = false;
        public int NoneValue = 0;
        public int IndexStride = 8;
        // The start holds a pointer to the array rather than the array itself (Infinite Warfare's weapon map:
        // exe+0x1fdbaf0 points to the map, and the handle in hand picks a 16-byte entry in it)
        public bool IndexDeref = false;
        // A list match: another field's value is looked up in a list in the game's own data (for example the
        // weapons the player carries); the place where it is found picks the entry read from this field's start
        // (Black Ops keeps one magazine count per carried weapon)
        public string MatchField = null;
        public long MatchList = -1;
        public int MatchStride = 4, MatchCount = 0, ValueStride = 4;
        // Per-player: the value sits in whichever of the profile's player slots is in use this run (Black Ops III
        // moves the local player between slots from one run to the next)
        public bool PerPlayer = false;
        // A search (names only): the entry moves between runs, so the start is the place in [start, start+FindBytes)
        // holding the 8-byte FindValue (with FindCheckValue at FindCheckAt from it, when given), plus FindThen.
        // WWII's HUD data model: entries of flags, id, label, type, value; the weapon name's label is fixed.
        public long FindBytes = 0, FindValue = 0, FindThen = 0, FindCheckAt = 0, FindCheckValue = -1;

        public static Field FromJson(object o, string where)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) throw new Exception(where + " must be an object or null");
            var f = new Field();
            object v;
            if (d.TryGetValue("module_offset", out v) && v != null) f.ModuleOffset = Hex(v, where);
            if (d.TryGetValue("pattern", out v) && v != null) f.Pattern = Logic.ParsePattern(Convert.ToString(v), where);
            if (d.TryGetValue("operand_at", out v)) f.OperandAt = Convert.ToInt32(v);
            if (d.TryGetValue("rip_relative", out v)) f.RipRelative = Convert.ToBoolean(v);
            if (d.TryGetValue("rip_end", out v)) f.RipEnd = Convert.ToInt32(v);
            if (d.TryGetValue("chain", out v) && v != null)
            {
                var list = v as System.Collections.ArrayList;
                if (list == null) throw new Exception(where + ".chain must be a list of offsets");
                f.Chain = new long[list.Count];
                for (int i = 0; i < list.Count; i++) f.Chain[i] = Hex(list[i], where + ".chain");
            }
            if (d.TryGetValue("type", out v)) f.Type = Convert.ToString(v);
            if (d.TryGetValue("index", out v) && v != null) f.IndexField = Convert.ToString(v);
            if (d.TryGetValue("index_mask", out v) && v != null) f.IndexMask = Hex(v, where + ".index_mask");
            if (d.TryGetValue("none_value", out v) && v != null) { f.HasNone = true; f.NoneValue = Convert.ToInt32(v); }
            if (d.TryGetValue("index_stride", out v)) f.IndexStride = Convert.ToInt32(v);
            if (d.TryGetValue("index_deref", out v)) f.IndexDeref = Convert.ToBoolean(v);
            if (f.IndexDeref && f.IndexField == null) throw new Exception(where + ".index_deref needs an index");
            if (f.IndexField != null && (f.IndexStride < 1 || f.IndexStride > 0x10000)) throw new Exception(where + ".index_stride must be 1 to 65536");
            if (d.TryGetValue("per_player", out v)) f.PerPlayer = Convert.ToBoolean(v);
            if (d.TryGetValue("match", out v) && v != null) f.MatchField = Convert.ToString(v);
            if (d.TryGetValue("match_list", out v) && v != null) f.MatchList = Hex(v, where + ".match_list");
            if (d.TryGetValue("match_stride", out v)) f.MatchStride = Convert.ToInt32(v);
            if (d.TryGetValue("match_count", out v)) f.MatchCount = Convert.ToInt32(v);
            if (d.TryGetValue("value_stride", out v)) f.ValueStride = Convert.ToInt32(v);
            if (f.MatchField != null && (f.MatchList < 0 || f.MatchCount < 1 || f.MatchCount > 256 || f.MatchStride < 1 || f.ValueStride < 1))
                throw new Exception(where + ": a match needs match_list, match_count 1-256, and positive match_stride and value_stride");
            if (f.MatchField != null && f.IndexField != null) throw new Exception(where + " cannot use both index and match");
            if (f.Type != "u8" && f.Type != "i32" && f.Type != "f32" && f.Type != "name") throw new Exception(where + ".type must be u8, i32, f32 or name");
            if (f.HasNone && f.Type != "i32") throw new Exception(where + ".none_value needs type i32");
            if (f.Type == "name" && (f.MatchField != null || f.PerPlayer || (f.IndexField != null && f.FindBytes > 0))) throw new Exception(where + ": a name is read through a pointer chain, with index at most");
            if (d.TryGetValue("find", out v) && v != null)
            {
                var fd = v as Dictionary<string, object>;
                if (fd == null) throw new Exception(where + ".find must be an object");
                object x;
                if (fd.TryGetValue("bytes", out x)) f.FindBytes = Hex(x, where + ".find.bytes");
                if (fd.TryGetValue("value", out x)) f.FindValue = Hex(x, where + ".find.value");
                if (fd.TryGetValue("then", out x)) f.FindThen = Hex(x, where + ".find.then");
                if (fd.TryGetValue("check_at", out x)) f.FindCheckAt = Hex(x, where + ".find.check_at");
                if (fd.TryGetValue("check_value", out x)) f.FindCheckValue = Hex(x, where + ".find.check_value");
                if (f.IndexField != null || f.MatchField != null || f.PerPlayer) throw new Exception(where + ".find cannot be combined with index, match or per_player");
                if (f.FindBytes < 8 || f.FindBytes > 0x400000 || f.FindValue == 0 || f.FindCheckAt % 8 != 0 || Math.Abs(f.FindCheckAt) > 0x100 || Math.Abs(f.FindThen) > 0x100)
                    throw new Exception(where + ".find needs bytes 8 to 0x400000, a non-zero value, and check_at (a multiple of 8) and then within 0x100");
            }
            if ((f.ModuleOffset < 0) == (f.Pattern == null)) throw new Exception(where + " needs exactly one of module_offset or pattern");
            if (f.Pattern != null && (f.OperandAt < 0 || f.OperandAt + 4 > f.Pattern.Length))
                throw new Exception(where + ".operand_at must point at 4 bytes inside the pattern");
            return f;
        }

        static long Hex(object v, string where)
        {
            string s = Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
            bool neg = s.StartsWith("-");
            if (neg) s = s.Substring(1);
            long n;
            bool ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)
                : long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
            if (!ok) throw new Exception(where + ": \"" + v + "\" is not a number (use 0x1A2B or 6699)");
            return neg ? -n : n;
        }
    }

    /// <summary>One game: which programs, which values, which numbers mean what.</summary>
    class Profile
    {
        public string Id, Name, Store = "steam", Modes = "", Status = "", SafetyNote = "";
        public long SteamAppId = 0;
        public int Bits = 64;
        public bool Enabled = true;
        public string[] Allowed = new string[0], Blocked = new string[0];
        public Dictionary<string, Field> Fields = new Dictionary<string, Field>();
        // the category of a gun built into a vehicle the player rides with no weapon in hand (Black Ops: the
        // Vorkuta motorcycle's shotgun), used while the profile's vehicle_gun reads non-zero
        public string VehicleGunKind = null;
        // text inside the name of a vehicle's own gun -> category ("vehicle_gun_names"; the name is read through
        // "vehicle_gun_name"). Wins over VehicleGunKind: Black Ops' gun truck and motorcycle share one vehicle_gun reading
        public List<KeyValuePair<string, string>> VehicleGunNames = new List<KeyValuePair<string, string>>();
        // the vehicle_gun readings vehicle_gun_kind applies to ("vehicle_gun_match"; empty: any non-zero reading).
        // Black Ops: the motorcycle reads 0xe100e1, the SR-71 operator screen 0x130013 (no gun: not a shotgun)
        public List<long> VehicleGunMatch = new List<long>();
        // a vehicle whose weapon is picked with the pad's buttons (Advanced Warfare's hover tank: X swarm missiles,
        // Y cannon, B EMP): "vehicle_buttons" names the vehicle_type reading, the button it starts on and a feel per
        // button. Needs game_clock, a value that moves only while the game runs, so a menu's button press is ignored
        public VehicleButtons Buttons = null;
        // levels (named by a weapon loaded only there) where on_turret with no weapon in hand is a vehicle being ridden,
        // not a gun ("turret_is_vehicle_levels"; Modern Warfare 3's underwater bike)
        public string[] TurretIsVehicle = new string[0];
        // mounted weapons that are no machine gun, by level ("mounted_level_feels": a weapon loaded only in that level, then
        // a state name; Modern Warfare 3's mortar). Every mounted weapon of that level gets it
        public List<KeyValuePair<string, string>> MountedLevelFeels = new List<KeyValuePair<string, string>>();
        // a mounted gun whose weapon is picked by the level's script (Modern Warfare 3's AC-130: 105, 40 and 25 mm, with
        // no weapon in hand): "script_gun" gives the game's table of script variables (exe offset, row size, rows), the
        // variable's name number and type, a weapon loaded only in that level, and a feel per value from 0
        public long ScriptTable = 0;
        public int ScriptStride = 0, ScriptRows = 0;
        public uint ScriptName = 0;              // row+8, low 24 bits: name number, then the type (6 = whole number)
        public string ScriptWeapon = null;
        public string[] ScriptFeels = new string[0];
        // classes (pistol, shotgun) whose guns get the automatic feel when their fire type reads automatic
        // ("auto_classes"; Modern Warfare 3's G18 and AA-12). Per game: list one only where its ordinary guns read single
        public string[] AutoClasses = new string[0];
        // in_menu values that mean a menu is open ("menu_values"); none listed: any value but 0
        public HashSet<int> MenuValues = new HashSet<int>();
        // "vehicle_without_weapon": in_vehicle counts only with no weapon in hand (Advanced Warfare: its flag also
        // flickers on with a gun out, seen in the mech suit)
        public bool VehicleWithoutWeapon = false;
        // an armed vehicle the player drives or flies: a weapon loaded only in its level -> the feel that replaces the
        // driving feel there ("vehicle_level_feels"; Advanced Warfare's jet)
        public List<KeyValuePair<string, string>> VehicleLevelFeels = new List<KeyValuePair<string, string>>();
        // a gun worked by remote control with no weapon in hand (Advanced Warfare's cargo ship railgun): "remote_gun"
        // gives the remote_state reading, a weapon that must be loaded in the level (the reading alone is a general
        // flag) and the feel
        public int RemoteValue = 0;
        public int HandsMask = 0, HandsValue = 0; // optional hands_only: these remote_state bits mean on_turret is not a gun
        public int GunMask = 0;                  // optional gun_in_use: any of these remote_state bits means a mounted gun
        public int RemoteMask = -1;             // optional "mask": only these bits of remote_state are compared
        public string RemoteWeapon = null, RemoteFeel = null;
        // a whole feel for a vehicle's built-in guns by vehicle_gun reading, where the vehicle fires two guns from the two triggers
        // (Black Ops' armoured river boat, 0xb600b6: R2 machine gun, L2 rockets); "vehicle_gun_feels".
        // Not by seat: the SR-71 operator screen can share the boat's seat number (5)
        public Dictionary<long, string> VehicleGunFeels = new Dictionary<long, string>();
        // the feel held while the profile's in_menu reads non-zero (main and pause menus), instead of handing the
        // controller back to the user's DSX profile (used by Black Ops)
        public string MenuFeel = null;
        public Dictionary<int, string> ClassMap = new Dictionary<int, string>(), FireMap = new Dictionary<int, string>(), VehicleMap = new Dictionary<int, string>();
        // For games whose weapon_class field is the weapon's name (WWII keeps no numeric class the program can
        // reach): name prefix -> category or fire type; the longest matching prefix wins
        public List<KeyValuePair<string, string>> ClassNames = new List<KeyValuePair<string, string>>(), FireNames = new List<KeyValuePair<string, string>>();
        // Campaign-only check for games that run every mode in one program: a name read through a pointer chain
        // (for example the first weapon in the loaded list) must end with this suffix ("_cp"), or nothing else is
        // read. Required when "needs_mode_check" is true; unreadable or wrong means the triggers stay off.
        public Field ModeCheck = null;
        public string ModeSuffix = null;
        // Or a list check (Infinite Warfare): the game's inline list of loaded zone names (ModeListCount slots of
        // ModeListStride bytes from the mode check's address) must hold the exact name ModeRequire ("common_sp")
        // and none of ModeRefuse ("common_mp", "common_cp"), so a stale campaign name left in an old slot never
        // passes while another mode is loaded.
        public long ModeListStride = 0;
        public int ModeListCount = 0;
        public string ModeRequire = null;
        public string[] ModeRefuse = new string[0];
        public bool NeedsModeCheck = false;
        // Controller bridge for games with no gamepad support (Modern Warfare 3; World at War menus only): pad inputs pressed as the game's own
        // keys and mouse, only while that game's window is in front. Null for every other game.
        public BridgeLayout Bridge = null;
        // Player slots for per_player fields: slot k sits at the field's address + SlotFirst + k * SlotStride; the
        // slot in use is the first whose "weapon" reads non-zero
        public long SlotFirst = 0, SlotStride = 0;
        public int SlotCount = 0;
        public static readonly string[] FieldNames = { "weapon", "weapon_def", "weapon_class", "fire_type", "ads", "clip", "in_game", "in_vehicle", "in_menu", "on_turret", "on_remote_gun", "on_mounted_gun", "vehicle", "vehicle_type", "vehicle_seat", "game_clock", "remote_state", "weapon_name", "vehicle_gun", "vehicle_ent", "vehicle_def", "vehicle_gun_name" };

        /// <summary>Ready to read: switched on and the one required value (the weapon's class) mapped.</summary>
        public bool ByName { get { Field f; return Fields.TryGetValue("weapon_class", out f) && f.Type == "name"; } }
        public bool Ready { get { return Enabled && Fields.ContainsKey("weapon_class") && (ByName ? ClassNames.Count > 0 : ClassMap.Count > 0) && (!NeedsModeCheck || (ModeCheck != null && (!string.IsNullOrEmpty(ModeSuffix) || !string.IsNullOrEmpty(ModeRequire)))); } }

        public static Profile Load(string path)
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
            if (d == null) throw new Exception(Path.GetFileName(path) + " is empty");
            string w = Path.GetFileName(path);
            var p = new Profile();
            object v;
            p.Id = Req(d, "id", w); p.Name = Req(d, "name", w);
            if (d.TryGetValue("store", out v)) p.Store = Convert.ToString(v);
            if (d.TryGetValue("modes", out v)) p.Modes = Convert.ToString(v);
            if (d.TryGetValue("status", out v)) p.Status = Convert.ToString(v);
            if (d.TryGetValue("safety_note", out v)) p.SafetyNote = Convert.ToString(v);
            if (d.TryGetValue("steam_app_id", out v) && v != null) p.SteamAppId = Convert.ToInt64(v);
            if (d.TryGetValue("bits", out v)) p.Bits = Convert.ToInt32(v);
            if (p.Bits != 32 && p.Bits != 64) throw new Exception(w + ": bits must be 32 or 64");
            if (d.TryGetValue("enabled", out v)) p.Enabled = Convert.ToBoolean(v);
            p.Allowed = Names(d, "allowed_exes", w);
            p.Blocked = Names(d, "blocked_exes", w);
            if (p.Allowed.Length == 0) throw new Exception(w + ": allowed_exes must name at least one program");
            foreach (string a in p.Allowed)
                foreach (string b in p.Blocked)
                    if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) throw new Exception(w + ": " + a + " is both allowed and blocked");
            if (d.TryGetValue("fields", out v) && v != null)
            {
                var fd = v as Dictionary<string, object>;
                if (fd == null) throw new Exception(w + ": fields must be an object");
                foreach (var kv in fd)
                {
                    if (Array.IndexOf(FieldNames, kv.Key) < 0) throw new Exception(w + ": unknown field \"" + kv.Key + "\" (use " + string.Join(", ", FieldNames) + ")");
                    if (kv.Value != null) p.Fields[kv.Key] = Field.FromJson(kv.Value, w + ": fields." + kv.Key);
                }
            }
            foreach (var kv in p.Fields)
            {
                string ix = kv.Value.IndexField ?? kv.Value.MatchField;
                if (ix == null) continue;
                // one level of nesting is allowed (a table lookup by a looked-up value, as Infinite Warfare's weapon
                // map gives the weapon number), never deeper and never a loop
                Field t = p.Fields.ContainsKey(ix) ? p.Fields[ix] : null;
                string ix2 = t == null ? null : (t.IndexField ?? t.MatchField);
                bool deepOk = ix2 == null || (ix2 != kv.Key && ix2 != ix && p.Fields.ContainsKey(ix2)
                                              && p.Fields[ix2].IndexField == null && p.Fields[ix2].MatchField == null);
                if (ix == kv.Key || t == null || !deepOk)
                    throw new Exception(w + ": fields." + kv.Key + ".index/match must name another mapped field, at most one lookup deep");
            }
            if (d.TryGetValue("needs_mode_check", out v)) p.NeedsModeCheck = Convert.ToBoolean(v);
            if (d.TryGetValue("player_slots", out v) && v != null)
            {
                var ps = v as Dictionary<string, object>;
                if (ps == null || !ps.ContainsKey("stride") || !ps.ContainsKey("count") || !ps.ContainsKey("first"))
                    throw new Exception(w + ": player_slots needs first, stride and count");
                p.SlotFirst = ParseNum(ps["first"], w + ": player_slots.first");
                p.SlotStride = ParseNum(ps["stride"], w + ": player_slots.stride");
                p.SlotCount = Convert.ToInt32(ps["count"]);
                if (p.SlotStride <= 0 || p.SlotCount < 1 || p.SlotCount > 64) throw new Exception(w + ": player_slots needs a positive stride and a count of 1 to 64");
            }
            if (d.TryGetValue("mode_check", out v) && v != null)
            {
                var mc = v as Dictionary<string, object>;
                if (mc == null || (mc.ContainsKey("suffix") == mc.ContainsKey("require")))
                    throw new Exception(w + ": mode_check needs a pointer chain and either a \"suffix\" or a \"require\" list check");
                if (mc.ContainsKey("suffix"))
                {
                    p.ModeSuffix = Convert.ToString(mc["suffix"]);
                    mc.Remove("suffix");
                }
                else
                {
                    p.ModeRequire = Convert.ToString(mc["require"]);
                    if (!mc.ContainsKey("list_stride") || !mc.ContainsKey("list_count")) throw new Exception(w + ": mode_check.require needs list_stride and list_count");
                    p.ModeListStride = ParseNum(mc["list_stride"], w + ": mode_check.list_stride");
                    p.ModeListCount = Convert.ToInt32(mc["list_count"]);
                    if (p.ModeListStride < 16 || p.ModeListStride > 0x10000 || p.ModeListCount < 1 || p.ModeListCount > 512 || string.IsNullOrEmpty(p.ModeRequire))
                        throw new Exception(w + ": mode_check list needs a stride of 16 to 65536, a count of 1 to 512 and a name");
                    if (mc.ContainsKey("refuse")) p.ModeRefuse = Names(mc, "refuse", w);
                    foreach (string k in new[] { "require", "list_stride", "list_count", "refuse" }) mc.Remove(k);
                }
                p.ModeCheck = Field.FromJson(mc, w + ": mode_check");
                if (p.ModeCheck.IndexField != null || p.ModeCheck.MatchField != null) throw new Exception(w + ": mode_check must be a plain pointer chain");
                if (p.ModeRequire != null && p.ModeCheck.Chain.Length > 0) throw new Exception(w + ": a mode_check list is read in place (no chain)");
            }
            if (d.TryGetValue("controller_bridge", out v) && v != null) p.Bridge = BridgeLayout.FromJson(v, w + ": controller_bridge");
            p.ClassMap = Map(d, "weapon_class_values", w, Logic.Categories);
            p.VehicleMap = Map(d, "vehicle_type_values", w, Logic.VehicleKinds);
            if (d.TryGetValue("vehicle_buttons", out v) && v != null) p.Buttons = VehicleButtons.FromJson(v, w + ".vehicle_buttons");
            if (p.Buttons != null && (!p.Fields.ContainsKey("vehicle_type") || !p.Fields.ContainsKey("game_clock") || !p.Fields.ContainsKey("on_turret")))
                throw new Exception(w + ".vehicle_buttons needs on_turret, vehicle_type and game_clock mapped");
            if (d.TryGetValue("remote_gun", out v) && v != null)
            {
                var m = v as Dictionary<string, object>;
                if (m == null || !m.ContainsKey("value") || !m.ContainsKey("level_weapon") || !m.ContainsKey("feel") || !p.Fields.ContainsKey("remote_state") || !p.Fields.ContainsKey("weapon"))
                    throw new Exception(w + ".remote_gun needs value, level_weapon and feel, with remote_state and weapon mapped");
                if (m.ContainsKey("mask")) p.RemoteMask = Convert.ToInt32(m["mask"]);
                p.RemoteValue = Convert.ToInt32(m["value"]); p.RemoteWeapon = Convert.ToString(m["level_weapon"]); p.RemoteFeel = Convert.ToString(m["feel"]);
                if (!Logic.DefaultFeels().ContainsKey(p.RemoteFeel)) throw new Exception(w + ".remote_gun.feel must name a feel");
            }
            if (d.TryGetValue("gun_in_use", out v) && v != null)
            {
                p.GunMask = Convert.ToInt32(v);
                if (p.GunMask == 0 || !p.Fields.ContainsKey("remote_state") || !p.Fields.ContainsKey("weapon"))
                    throw new Exception(w + ".gun_in_use needs a mask (not 0), with remote_state and weapon mapped");
            }
            if (d.TryGetValue("hands_only", out v) && v != null)
            {
                var m = v as Dictionary<string, object>;
                if (m == null || !m.ContainsKey("mask") || !m.ContainsKey("value") || Convert.ToInt32(m["mask"]) == 0
                    || !p.Fields.ContainsKey("remote_state") || !p.Fields.ContainsKey("on_turret") || !p.Fields.ContainsKey("weapon"))
                    throw new Exception(w + ".hands_only needs a mask (not 0) and a value, with remote_state, on_turret and weapon mapped");
                p.HandsMask = Convert.ToInt32(m["mask"]); p.HandsValue = Convert.ToInt32(m["value"]);
            }
            if (d.TryGetValue("vehicle_level_feels", out v) && v != null)
            {
                var m = v as Dictionary<string, object>;
                if (m == null || !p.Fields.ContainsKey("in_vehicle")) throw new Exception(w + ".vehicle_level_feels: weapon names naming feels, with in_vehicle mapped");
                foreach (var kv in m)
                {
                    string feel = kv.Value as string;
                    if (feel == null || !Logic.DefaultFeels().ContainsKey(feel)) throw new Exception(w + ".vehicle_level_feels." + kv.Key + " must name a feel");
                    p.VehicleLevelFeels.Add(new KeyValuePair<string, string>(kv.Key, feel));
                }
            }
            if (d.TryGetValue("vehicle_without_weapon", out v)) p.VehicleWithoutWeapon = Convert.ToBoolean(v);
            if (p.VehicleWithoutWeapon && !p.Fields.ContainsKey("weapon")) throw new Exception(w + ".vehicle_without_weapon needs weapon mapped");
            if (d.TryGetValue("menu_values", out v)) foreach (object o in (System.Collections.IEnumerable)v) p.MenuValues.Add(Convert.ToInt32(o));
            if (d.TryGetValue("mounted_level_feels", out v))
            {
                foreach (var kv in (Dictionary<string, object>)v)
                {
                    string feel = Convert.ToString(kv.Value);
                    if (!Logic.DefaultFeels().ContainsKey(feel)) throw new Exception(w + ".mounted_level_feels: unknown feel " + feel);
                    p.MountedLevelFeels.Add(new KeyValuePair<string, string>(kv.Key, feel));
                }
                if (!p.Fields.ContainsKey("on_turret")) throw new Exception(w + ".mounted_level_feels needs on_turret mapped");
            }
            if (d.TryGetValue("script_gun", out v) && v != null)
            {
                var m = v as Dictionary<string, object>;
                foreach (string k in new[] { "table", "row_bytes", "rows", "name", "level_weapon", "feels" })
                    if (m == null || !m.ContainsKey(k)) throw new Exception(w + ".script_gun needs " + k);
                p.ScriptTable = Convert.ToInt64(Convert.ToString(m["table"]), 16);
                p.ScriptStride = Convert.ToInt32(m["row_bytes"]); p.ScriptRows = Convert.ToInt32(m["rows"]);
                p.ScriptName = Convert.ToUInt32(Convert.ToString(m["name"]), 16);
                p.ScriptWeapon = Convert.ToString(m["level_weapon"]);
                p.ScriptFeels = Names(m, "feels", w + ".script_gun");
                foreach (string n in p.ScriptFeels) if (!Logic.DefaultFeels().ContainsKey(n)) throw new Exception(w + ".script_gun.feels: unknown feel " + n);
                if (p.ScriptStride < 12 || p.ScriptStride > 64 || p.ScriptRows < 1 || p.ScriptRows > 200000 || p.ScriptTable <= 0) throw new Exception(w + ".script_gun: table out of range");
                if (!p.Fields.ContainsKey("on_turret")) throw new Exception(w + ".script_gun needs on_turret mapped");
            }
            if (d.ContainsKey("auto_classes"))
            {
                p.AutoClasses = Names(d, "auto_classes", w);
                foreach (string n in p.AutoClasses) if (n != "pistol" && n != "shotgun") throw new Exception(w + ".auto_classes takes pistol and shotgun only");
            }
            if (d.ContainsKey("turret_is_vehicle_levels"))
            {
                p.TurretIsVehicle = Names(d, "turret_is_vehicle_levels", w);
                if (!p.Fields.ContainsKey("on_turret") || !p.Fields.ContainsKey("weapon")) throw new Exception(w + ".turret_is_vehicle_levels needs on_turret and weapon mapped");
            }
            if (d.ContainsKey("menu_feel"))
            {
                p.MenuFeel = d["menu_feel"] as string;
                if (p.MenuFeel == null || !Logic.DefaultFeels().ContainsKey(p.MenuFeel)) throw new Exception(w + ".menu_feel must name a feel");
            }
            if (d.ContainsKey("vehicle_gun_feels"))
            {
                var m = d["vehicle_gun_feels"] as Dictionary<string, object>;
                if (m == null) throw new Exception(w + ".vehicle_gun_feels must be an object");
                var feels = Logic.DefaultFeels();
                foreach (var kv in m)
                {
                    long reading; string feel = kv.Value as string;
                    if (!long.TryParse(kv.Key, out reading) || feel == null || !feels.ContainsKey(feel)) throw new Exception(w + ".vehicle_gun_feels: vehicle_gun readings naming feels");
                    p.VehicleGunFeels[reading] = feel;
                }
            }
            if (d.ContainsKey("vehicle_gun_names"))
            {
                var m = d["vehicle_gun_names"] as Dictionary<string, object>;
                if (m == null) throw new Exception(w + ".vehicle_gun_names must be an object");
                foreach (var kv in m)
                {
                    var arr = kv.Value as System.Collections.ArrayList;
                    if (arr == null || Array.IndexOf(Logic.Categories, kv.Key) < 0) throw new Exception(w + ".vehicle_gun_names: weapon categories, each a list of texts");
                    foreach (object o in arr)
                    {
                        string t = o as string;
                        if (string.IsNullOrEmpty(t)) throw new Exception(w + ".vehicle_gun_names: each text must be a non-empty string");
                        p.VehicleGunNames.Add(new KeyValuePair<string, string>(t, kv.Key));
                    }
                }
            }
            if (d.ContainsKey("vehicle_gun_match"))
            {
                var arr = d["vehicle_gun_match"] as System.Collections.ArrayList;
                if (arr == null) throw new Exception(w + ".vehicle_gun_match must be a list of numbers");
                foreach (object o in arr) p.VehicleGunMatch.Add(Convert.ToInt64(o, CultureInfo.InvariantCulture));
            }
            if (d.ContainsKey("vehicle_gun_kind"))
            {
                p.VehicleGunKind = d["vehicle_gun_kind"] as string;
                if (p.VehicleGunKind == null || Array.IndexOf(Logic.Categories, p.VehicleGunKind) < 0) throw new Exception(w + ".vehicle_gun_kind must be one of the weapon categories");
            }
            p.FireMap = Map(d, "fire_type_values", w, Logic.FireTypes);
            p.ClassNames = NameMap(d, "weapon_class_names", w, Logic.Categories);
            p.FireNames = NameMap(d, "fire_type_names", w, Logic.FireTypes);
            foreach (var kv in p.Fields)
                if (kv.Value.Type == "name" && kv.Key != "weapon_class" && kv.Key != "weapon_name")
                    throw new Exception(w + ": only weapon_class or weapon_name may be read as a name (fire_type_names use the same name)");
            if (p.ByName && p.ClassMap.Count > 0) throw new Exception(w + ": a weapon_class read as a name uses weapon_class_names, not weapon_class_values");
            return p;
        }

        /// <summary>{"category": ["name prefix", ...]} -> (prefix, category) pairs, each category from the allowed list
        /// and each prefix given once.</summary>
        static List<KeyValuePair<string, string>> NameMap(Dictionary<string, object> d, string k, string w, string[] allowed)
        {
            var r = new List<KeyValuePair<string, string>>();
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return r;
            var m = v as Dictionary<string, object>;
            if (m == null) throw new Exception(w + ": " + k + " must be an object");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in m)
            {
                if (Array.IndexOf(allowed, kv.Key) < 0) throw new Exception(w + ": " + k + " has unknown name \"" + kv.Key + "\" (use " + string.Join(", ", allowed) + ")");
                var list = kv.Value as System.Collections.ArrayList;
                if (list == null) throw new Exception(w + ": " + k + "." + kv.Key + " must be a list of weapon names");
                foreach (object n in list)
                {
                    string s = Convert.ToString(n).Trim();
                    if (s.Length == 0 || !seen.Add(s)) throw new Exception(w + ": " + k + " gives \"" + s + "\" twice or empty");
                    r.Add(new KeyValuePair<string, string>(s, kv.Key));
                }
            }
            return r;
        }

        static long ParseNum(object v, string where)
        {
            string s = Convert.ToString(v, CultureInfo.InvariantCulture).Trim();
            bool neg = s.StartsWith("-");
            if (neg) s = s.Substring(1);
            long n;
            bool ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)
                : long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
            if (!ok) throw new Exception(where + ": \"" + v + "\" is not a number");
            return neg ? -n : n;
        }

        static string Req(Dictionary<string, object> d, string k, string w)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null || Convert.ToString(v).Trim() == "") throw new Exception(w + ": \"" + k + "\" is required");
            return Convert.ToString(v);
        }

        static string[] Names(Dictionary<string, object> d, string k, string w)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return new string[0];
            var list = v as System.Collections.ArrayList;
            if (list == null) throw new Exception(w + ": " + k + " must be a list of program names");
            var r = new string[list.Count];
            for (int i = 0; i < list.Count; i++) r[i] = Path.GetFileNameWithoutExtension(Convert.ToString(list[i]));
            return r;
        }

        /// <summary>{"name": [numbers...]} -> number -> name, each name from the allowed list.</summary>
        static Dictionary<int, string> Map(Dictionary<string, object> d, string k, string w, string[] allowed)
        {
            var r = new Dictionary<int, string>();
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return r;
            var m = v as Dictionary<string, object>;
            if (m == null) throw new Exception(w + ": " + k + " must be an object");
            foreach (var kv in m)
            {
                if (Array.IndexOf(allowed, kv.Key) < 0) throw new Exception(w + ": " + k + " has unknown name \"" + kv.Key + "\" (use " + string.Join(", ", allowed) + ")");
                var list = kv.Value as System.Collections.ArrayList;
                if (list == null) throw new Exception(w + ": " + k + "." + kv.Key + " must be a list of numbers");
                foreach (object n in list)
                {
                    int i = Convert.ToInt32(n);
                    if (r.ContainsKey(i)) throw new Exception(w + ": " + k + " gives " + i + " two names");
                    r[i] = kv.Key;
                }
            }
            return r;
        }

        public bool IsAllowed(string exe) { return Has(Allowed, exe); }
        public bool IsBlocked(string exe) { return Has(Blocked, exe); }
        static bool Has(string[] list, string exe)
        {
            foreach (string s in list) if (string.Equals(s, exe, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    class Config
    {
        public int DsxPort = 6969, Controller = 0, PollHz = 30, L2Threshold = 30;
        public double ResendSeconds = 2.0;
        public bool XInputAim = true, PortFromDsx = true;
        // Audio haptics (DSX's Haptics instruction, form 2): the game's own sound drives the controller's haptics,
        // at full strength by default. Gain 1-100 % of the user's haptics
        // strength in DSX (never more); band 0 full, 1 low, 2 high. Needs DSX 3 Beta 3 or later.
        public bool AudioHaptics = true;
        public int HapticsGain = 100, HapticsBand = 0;
        public static readonly string[] Bands = { "full", "low", "high" };
        // DSX 3 TriggerMode numbers (Models.cs in Paliverse's DSX Mod SDK)
        public static readonly Dictionary<string, int> Modes = new Dictionary<string, int> {
            {"OFF", 20}, {"FEEDBACK", 21}, {"WEAPON", 22}, {"VIBRATION", 23}, {"SLOPE_FEEDBACK", 24},
            {"MULTIPLE_POSITION_FEEDBACK", 25}, {"MULTIPLE_POSITION_VIBRATION", 26} };
        // The numbers each mode takes, {lowest, highest} each, from the SDK's protocol guide
        public static readonly Dictionary<string, int[][]> Ranges = new Dictionary<string, int[][]> {
            {"OFF", new int[0][]},
            {"FEEDBACK", new[] { new[] {1, 9}, new[] {1, 8} }},
            {"WEAPON", new[] { new[] {2, 7}, new[] {3, 8}, new[] {1, 8} }},
            {"VIBRATION", new[] { new[] {1, 9}, new[] {1, 8}, new[] {1, 40} }},
            {"SLOPE_FEEDBACK", new[] { new[] {1, 8}, new[] {2, 9}, new[] {1, 8}, new[] {1, 8} }},
            {"MULTIPLE_POSITION_FEEDBACK", Repeat(new[] {0, 8}, 10, null)},
            {"MULTIPLE_POSITION_VIBRATION", Repeat(new[] {0, 8}, 10, new[] {1, 40})} };

        static int[][] Repeat(int[] range, int n, int[] first)
        {
            var r = new List<int[]>();
            if (first != null) r.Add(first);
            for (int i = 0; i < n; i++) r.Add(range);
            return r.ToArray();
        }

        // Default feels: [left], [right] per state. A state is a weapon category, "_ads" when aiming down sights;
        // "empty" when the magazine is empty. Tunable in CoDTriggers.json under "feels".
        public Dictionary<string, object[][]> Feels = Logic.DefaultFeels();
        public const string ModId = "CoDTriggers";

        public static Config Load(string path)
        {
            Config c = new Config();
            if (File.Exists(path))
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                object v;
                if (d.TryGetValue("dsx_port", out v)) { c.DsxPort = Convert.ToInt32(v); c.PortFromDsx = false; }
                if (d.TryGetValue("controller", out v)) c.Controller = Convert.ToInt32(v);
                if (d.TryGetValue("audio_haptics", out v)) c.AudioHaptics = Convert.ToBoolean(v);
                if (d.TryGetValue("audio_haptics_gain", out v)) c.HapticsGain = Convert.ToInt32(v);
                if (d.TryGetValue("audio_haptics_band", out v))
                {
                    c.HapticsBand = Array.IndexOf(Bands, Convert.ToString(v).ToLowerInvariant());
                    if (c.HapticsBand < 0) throw new Exception("audio_haptics_band must be \"full\", \"low\" or \"high\"");
                }
                if (d.TryGetValue("xinput_aim", out v)) c.XInputAim = Convert.ToBoolean(v);
                if (d.TryGetValue("xinput_l2_threshold", out v)) c.L2Threshold = Convert.ToInt32(v);
                if (d.TryGetValue("feels", out v))
                {
                    var feels = v as Dictionary<string, object>;
                    if (feels == null) throw new Exception("\"feels\" must be an object");
                    foreach (var kv in feels)
                    {
                        var f = kv.Value as Dictionary<string, object>;
                        if (f == null || !f.ContainsKey("left") || !f.ContainsKey("right"))
                            throw new Exception("feel \"" + kv.Key + "\" needs \"left\" and \"right\"");
                        c.Feels[kv.Key] = new[] { ToArr(f["left"], kv.Key), ToArr(f["right"], kv.Key) };
                    }
                }
            }
            if (c.PortFromDsx)
            {
                string portFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DSX", "DSX_UDP_PortNumber.txt");
                try { if (File.Exists(portFile)) { int p = Logic.PortFromText(File.ReadAllText(portFile)); if (p > 0) c.DsxPort = p; } }
                catch (Exception) { }
            }
            if (c.DsxPort < 1 || c.DsxPort > 65535) throw new Exception("dsx_port must be 1 to 65535");
            if (c.Controller < -1 || c.Controller > 255) throw new Exception("controller must be -1 (the one selected in DSX) to 255");
            if (c.HapticsGain < 1 || c.HapticsGain > 100) throw new Exception("audio_haptics_gain must be 1 to 100");
            if (c.L2Threshold < 0 || c.L2Threshold > 254) throw new Exception("xinput_l2_threshold must be 0 to 254");
            foreach (var kv in c.Feels) Logic.Packet(c, kv.Key, 0);   // throws on an unknown mode or a bad number
            return c;
        }

        static object[] ToArr(object o, string feel)
        {
            var list = o as System.Collections.ArrayList;
            if (list == null || list.Count == 0) throw new Exception("feel \"" + feel + "\": each side needs [mode, numbers...]");
            return list.ToArray();
        }
    }

    static class Logic
    {
        // Weapon categories a profile's weapon_class_values may name, and fire types for fire_type_values
        // "turret": a mounted gun held as a weapon (MW2 Campaign Remastered's minigun_laatpv_player, class 8); it gets
        // the machine-gun feel with its magazine ignored, since mounted guns read 0 there
        // "cannon": a tank's main gun, one heavy shell per pull; normally reached through vehicle_type_values
        public static readonly string[] Categories = { "rifle", "mg", "smg", "shotgun", "pistol", "sniper", "launcher", "grenade", "melee", "none", "turret", "cannon" };
        public static readonly string[] VehicleKinds = { "cannon" };

        /// <summary>remote_state shows the remote or fixed gun: the masked bits equal the profile's value.</summary>
        public static bool RemoteOn(double state, int mask, int value)
        {
            return !double.IsNaN(state) && state >= int.MinValue && state <= int.MaxValue && ((int)state & mask) == value;
        }

        /// <summary>The weapon flags show a mounted gun in use: a masked bit set, with no weapon in hand.</summary>
        public static bool GunInUse(double state, int mask, double weapon)
        {
            return mask != 0 && weapon == 0 && !double.IsNaN(state) && state >= int.MinValue && state <= int.MaxValue && ((int)state & mask) != 0;
        }

        /// <summary>The second mounted-gun marker (on_mounted_gun): set, with no weapon in hand.</summary>
        public static bool Mounted(double marker, double weapon) { return !double.IsNaN(marker) && marker != 0 && weapon == 0; }

        /// <summary>On a mounted gun: "cannon" when the profile names the vehicle's type as one, else the MG feel.</summary>
        public static string MountedKind(Dictionary<int, string> vehicleMap, double vehicleType)
        {
            string k;
            return !double.IsNaN(vehicleType) && vehicleMap.TryGetValue((int)vehicleType, out k) ? k : "mg";
        }
        /// <summary>In a vehicle but not at its wheel (Black Ops: the boat's gunner seat, a helicopter's passenger seat).
        /// The seat counts only while in a vehicle: it keeps its last value on foot.</summary>
        public static bool Passenger(double inVehicle, double seat)
        {
            return !double.IsNaN(inVehicle) && inVehicle != 0 && !double.IsNaN(seat) && seat != 0;
        }
        /// <summary>At the wheel: in a vehicle, not a passenger and, where the profile asks, with no weapon in hand.</summary>
        public static bool Driving(double inVehicle, bool passenger, bool withoutWeapon, double weapon)
        {
            return !double.IsNaN(inVehicle) && inVehicle != 0 && !passenger && !(withoutWeapon && !double.IsNaN(weapon) && weapon != 0);
        }
        public static readonly string[] FireTypes = { "auto", "semi", "burst", "charge" };

        /// <summary>Category (from weapon_class) and fire type -> the feel's base name.</summary>
        /// <summary>The text before the first NUL if it is 1 to 63 printable ASCII characters, else null.</summary>
        /// <summary>The first 8-aligned offset in the region holding the 8-byte value (and, when checkValue is not -1,
        /// holding checkValue at checkAt from it), or -1.</summary>
        public static long FindEntry(byte[] region, long value, long checkAt, long checkValue)
        {
            for (int i = 0; i + 8 <= region.Length; i += 8)
            {
                if (BitConverter.ToInt64(region, i) != value) continue;
                if (checkValue != -1)
                {
                    long j = i + checkAt;
                    if (j < 0 || j + 8 > region.Length || BitConverter.ToInt64(region, (int)j) != checkValue) continue;
                }
                return i;
            }
            return -1;
        }

        public static string AsciiName(byte[] b)
        {
            if (b == null) return null;
            int end = Array.IndexOf(b, (byte)0);
            if (end <= 0 || end > 63) return null;
            for (int i = 0; i < end; i++) if (b[i] < 0x21 || b[i] > 0x7e) return null;
            return Encoding.ASCII.GetString(b, 0, end);
        }

        /// <summary>The value of the longest prefix in the list that the name starts with (ignoring case), or null.
        /// A prefix only matches whole name parts: the name must end there or go on with "_" or "+" (WWII adds
        /// attachments with "+": mg42_sp+bipod_sp).</summary>
        public static string ByName(List<KeyValuePair<string, string>> list, string name)
        {
            if (name == null || list == null) return null;
            string best = null; int bestLen = -1;
            foreach (var kv in list)
            {
                string p = kv.Key;
                if (p.Length <= bestLen || !name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Length > p.Length && name[p.Length] != '_' && name[p.Length] != '+') continue;
                best = kv.Value; bestLen = p.Length;
            }
            return best;
        }

        /// <summary>The category whose text appears anywhere in the gun's name, or null.</summary>
        public static string ByPart(List<KeyValuePair<string, string>> list, string name)
        {
            if (name == null || list == null) return null;
            foreach (var kv in list)
                if (name.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) return kv.Value;
            return null;
        }

        public static bool MenuOpen(double value, HashSet<int> menuValues)
        {
            if (double.IsNaN(value) || value == 0) return false;
            return menuValues.Count == 0 || menuValues.Contains((int)value);
        }

        /// <summary>The category a gun's feel is looked up by: an automatic pistol or shotgun counts as an SMG where the profile says so.</summary>
        public static string Category(string cat, string fire, string[] autoClasses)
        {
            return fire == "auto" && Array.IndexOf(autoClasses, cat) >= 0 ? "smg" : cat;
        }

        public static string Kind(string cat, string fire)
        {
            if (cat == null) return null;
            switch (cat)
            {
                case "shotgun": case "pistol": case "sniper": case "launcher": case "grenade": case "melee": case "none": case "cannon": return cat;
            }
            // rifles, machine guns and SMGs: the fire type decides, else their usual one
            if (fire == "semi") return "semi";
            if (fire == "burst") return "burst";
            if (fire == "charge") return "launcher";
            return "auto";
        }

        /// <summary>The state name the feels are looked up by; "unknown" hands the controller back to the user's
        /// own DSX profile (not in a game, unreadable, or a number the profile does not know).</summary>
        public static string StateName(bool inGame, string kind, bool ads, int clip)
        {
            if (!inGame || kind == null) return "unknown";
            if (kind == "none" || kind == "melee") return "none";
            bool firesAmmo = kind != "grenade";
            if (firesAmmo && clip == 0) return ads ? "empty_ads" : "empty";
            return ads ? kind + "_ads" : kind;
        }

        public static Dictionary<string, object[][]> DefaultFeels()
        {
            Func<object[], object[], object[][]> f = (l, r) => new[] { l, r };
            // Full strength throughout (tuned in play testing): every strength and amplitude at
            // DSX 3's maximum (8), resistance starting early in the pull
            object[] off = { "OFF" }, aim = { "FEEDBACK", 1, 6 }, aimHeavy = { "FEEDBACK", 1, 8 };
            var d = new Dictionary<string, object[][]>();
            // R2: semi-automatics break like a trigger; automatics buzz; shotguns, snipers and launchers are heavy
            d["auto"] = f(aim, new object[] { "VIBRATION", 2, 8, 14 });
            d["burst"] = f(aim, new object[] { "VIBRATION", 2, 8, 9 });
            d["semi"] = f(aim, new object[] { "WEAPON", 2, 5, 8 });
            d["pistol"] = f(aim, new object[] { "WEAPON", 2, 5, 8 });
            d["shotgun"] = f(aim, new object[] { "WEAPON", 2, 6, 8 });
            d["sniper"] = f(aimHeavy, new object[] { "WEAPON", 2, 7, 8 });
            // a tank's main gun: the longest, heaviest break WEAPON allows (sniper: 2 to 7)
            d["cannon"] = f(aim, new object[] { "WEAPON", 2, 8, 8 });
            // a fixed sniper rifle that is always scoped (Modern Warfare 3): nothing to aim with, so L2 is slack
            d["sniper_fixed"] = f(off, new object[] { "WEAPON", 2, 7, 8 });
            d["launcher"] = f(aimHeavy, new object[] { "FEEDBACK", 2, 8 });
            d["grenade"] = f(off, new object[] { "FEEDBACK", 2, 6 });
            d["none"] = f(off, off);
            // a vehicle firing a machine gun from R2 and rockets from L2 (Black Ops' armoured river boat)
            d["mg_rockets"] = f(new object[] { "FEEDBACK", 2, 8 }, new object[] { "VIBRATION", 2, 8, 14 });
            // the other way round (Advanced Warfare's jet): missiles on R2, the machine gun on L2
            d["rockets_mg"] = f(new object[] { "VIBRATION", 2, 8, 14 }, new object[] { "FEEDBACK", 2, 8 });
            d["empty"] = f(aim, off);
            // Driving (tuned in Black Ops' Cuba car escape): throttle resistance building through the
            // R2 pull, and a firm brake on L2
            d["drive"] = f(new object[] { "FEEDBACK", 3, 8 }, new object[] { "SLOPE_FEEDBACK", 2, 9, 3, 8 });
            foreach (string k in new[] { "auto", "burst", "semi", "pistol", "shotgun", "sniper", "cannon", "launcher", "grenade", "empty" })
            {
                // aiming down sights: L2 keeps a firm hold while held (it sits fully pressed, so the feel is light
                // compared with the pull in)
                object[][] b = d[k];
                d[k + "_ads"] = f(new object[] { "FEEDBACK", 1, 5 }, b[1]);
            }
            return d;
        }

        /// <summary>The DSX message for a feel. "unknown" (or no such feel) sends ResetToUserSettings (type 7).</summary>
        public static string Packet(Config c, string state, long appId)
        {
            var sb = new StringBuilder("{\"ModId\":\"" + Config.ModId + "\"" + (appId > 0 ? ",\"AppId\":" + appId : "")
                                       + ",\"Diagnostics\":true,\"instructions\":[");
            object[][] feel;
            if (!c.Feels.TryGetValue(state, out feel))
                return sb.Append("{\"type\":7,\"parameters\":[").Append(c.Controller).Append("]}]}").ToString();
            for (int side = 0; side < 2; side++)
            {
                object[] f = feel[side];
                string mode = f[0] as string;
                if (mode == null || !Config.Modes.ContainsKey(mode))
                    throw new Exception("feel \"" + state + "\": unknown mode \"" + f[0] + "\" (use " + string.Join(", ", Config.Modes.Keys) + ")");
                int[][] ranges = Config.Ranges[mode];
                if (f.Length - 1 != ranges.Length)
                    throw new Exception("feel \"" + state + "\": " + mode + " takes " + ranges.Length + " numbers, not " + (f.Length - 1));
                sb.Append(side == 0 ? "" : ",");
                sb.Append("{\"type\":1,\"parameters\":[").Append(c.Controller).Append(',').Append(side + 1).Append(',').Append(Config.Modes[mode]);
                for (int i = 1; i < f.Length; i++)
                {
                    int n;
                    try { n = Convert.ToInt32(f[i]); } catch (Exception) { throw new Exception("feel \"" + state + "\": \"" + f[i] + "\" is not a number"); }
                    if ((f[i] is decimal && (decimal)f[i] != n) || (f[i] is double && (double)f[i] != n))
                        throw new Exception("feel \"" + state + "\": " + f[i] + " is not a whole number");
                    if (n < ranges[i - 1][0] || n > ranges[i - 1][1])
                        throw new Exception("feel \"" + state + "\": " + mode + " number " + i + " is " + n + ", outside " + ranges[i - 1][0] + " to " + ranges[i - 1][1]);
                    sb.Append(',').Append(n);
                }
                sb.Append("]}");
            }
            return sb.Append("]}").ToString();
        }

        public static string[] ReplyNotes(Dictionary<string, object> reply)
        {
            var notes = new List<string>();
            object v;
            if (reply.TryGetValue("isControllerConnected", out v) && v is bool && !(bool)v) notes.Add("DSX sees no controller connected.");
            if (reply.TryGetValue("Diagnostics", out v) && v is System.Collections.ArrayList)
                foreach (object o in (System.Collections.ArrayList)v)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    object code, msg;
                    d.TryGetValue("Code", out code); d.TryGetValue("Message", out msg);
                    string cs = code == null ? "" : code.ToString();
                    string hint = cs == "DisabledByUser" ? " In DSX, turn on Settings > Networking > Mod system > Let mods control adaptive triggers."
                                : cs == "NotActivated" ? " DSX is not activated for controller output right now."
                                : cs == "NoController" ? " Connect the controller, or set \"controller\" in CoDTriggers.json." : "";
                    notes.Add("DSX did not apply part of a message (" + cs + (msg == null ? "" : ": " + msg) + ")." + hint);
                }
            return notes.ToArray();
        }

        /// <summary>Haptics form 2: DSX captures the sound of the game named by AppId (from the user's DSX game
        /// library) and drives the controller's haptics with it. Null when the game has no store id (DSX could
        /// not tell which game's sound to use).</summary>
        public static string HapticsRoutePacket(Config c, long appId)
        {
            if (appId <= 0) return null;
            return "{\"ModId\":\"" + Config.ModId + "\",\"AppId\":" + appId + ",\"Diagnostics\":true,\"instructions\":[{\"type\":10,\"parameters\":["
                   + c.Controller + ",2," + c.HapticsGain + "," + c.HapticsBand + "]}]}";
        }

        /// <summary>"on" (taken), "old" (this DSX predates mod haptics), "retry" (busy or no controller yet), or
        /// "refused:CODE: message".</summary>
        public static string HapticsOutcome(Dictionary<string, object> reply)
        {
            object v;
            if (!reply.TryGetValue("Diagnostics", out v) || !(v is System.Collections.ArrayList)) return "old";
            var list = (System.Collections.ArrayList)v;
            if (list.Count == 0) return "on";
            var d = list[0] as Dictionary<string, object>;
            object code = null, msg = null;
            if (d != null) { d.TryGetValue("Code", out code); d.TryGetValue("Message", out msg); }
            string cs = code == null ? "" : code.ToString();
            if (cs == "RateLimited" || cs == "NoController") return "retry";
            if (cs == "InvalidInstruction") return "old";
            return "refused:" + cs + (msg == null ? "" : ": " + msg);
        }

        public static int PortFromText(string text)
        {
            int p;
            return text != null && int.TryParse(text.Trim(), out p) && p >= 1 && p <= 65535 ? p : -1;
        }

        public static int[] ParsePattern(string s, string where)
        {
            var parts = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) throw new Exception(where + ".pattern is too short to be unique");
            var r = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "??" || parts[i] == "?") { r[i] = -1; continue; }
                int b;
                if (!int.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b) || b > 255)
                    throw new Exception(where + ".pattern: \"" + parts[i] + "\" is not a byte (use 8B 0D ?? ?? ?? ??)");
                r[i] = b;
            }
            if (r[0] < 0) throw new Exception(where + ".pattern must not start with a wildcard");
            return r;
        }

        public static int Find(byte[] buf, int[] pat)
        {
            for (int i = 0; i + pat.Length <= buf.Length; i++)
            {
                if (buf[i] != pat[0]) continue;
                bool ok = true;
                for (int k = 1; k < pat.Length && ok; k++) ok = pat[k] < 0 || buf[i + k] == pat[k];
                if (ok) return i;
            }
            return -1;
        }

        // Process names of community multiplayer clients: while any runs, CoDTriggers reads nothing.
        public static readonly string[] CommunityClients = {
            "plutonium-bootstrapper-win32", "plutonium-launcher-win32", "plutonium", "iw4x", "iw4x-launcher", "alterware-launcher",
            "boiii", "t7x", "h1-mod", "h2-mod", "s1x", "s1-mod", "iw6x", "iw5-mod", "iw7-mod", "s2-mod", "t5x", "t4m", "t6x", "xlabs" };
        // Words that mark a community client's own module loaded into a game (checked on the game's modules)
        public static readonly string[] CommunityModules = { "plutonium", "iw4x", "boiii", "t7x", "h1-mod", "h2-mod", "s1x", "iw6x", "iw5-mod", "iw7-mod", "s2-mod", "alterware", "xlabs" };

        public static bool IsCommunityModule(string module)
        {
            string m = module.ToLowerInvariant();
            foreach (string w in CommunityModules) if (m.Contains(w)) return true;
            return false;
        }

        /// <summary>The mode check's test: a plain printable name ending with the suffix (case matters).</summary>
        public static bool EndsWithMode(string name, string suffix)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(suffix) || name.Length > 63) return false;
            foreach (char ch in name) if (ch < 32 || ch > 126) return false;
            return name.EndsWith(suffix, StringComparison.Ordinal);
        }

        /// <summary>The list mode check's test: some slot names exactly the required zone and none names a refused one.
        /// Each slot starts with a zero-ended name; a slot whose name is empty or not plain text counts as empty.</summary>
        public static bool ZoneListOk(byte[] list, int stride, int count, string require, string[] refuse)
        {
            if (list == null || stride < 16 || string.IsNullOrEmpty(require)) return false;
            bool found = false;
            for (int k = 0; k < count && (long)(k + 1) * stride <= list.Length; k++)
            {
                int o = k * stride, end = Array.IndexOf(list, (byte)0, o, Math.Min(64, stride));
                if (end <= o) continue;
                bool plain = true;
                for (int i = o; i < end; i++) if (list[i] < 32 || list[i] > 126) { plain = false; break; }
                if (!plain) continue;
                string name = Encoding.ASCII.GetString(list, o, end - o);
                if (refuse != null) foreach (string r in refuse) if (name == r) return false;
                if (name == require) found = true;
            }
            return found;
        }

        public static bool IsCommunityClient(string process)
        {
            foreach (string w in CommunityClients) if (string.Equals(w, process, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    /// <summary>Audio haptics through DSX, on its own local socket (as in GoWTriggers 1.1): asks when a game's
    /// triggers start, again after a release or after DSX went away, and gives up for the run when DSX is too old
    /// or refuses, saying why once.</summary>
    class HapticsLink
    {
        readonly UdpClient sock;
        readonly Config cfg;
        volatile int state = 0;                  // 0 not on, 1 asked, 2 on, -1 not available this run
        readonly Stopwatch lastAsk = new Stopwatch();
        string said = "";
        public long AppId = 0;

        public HapticsLink(Config c)
        {
            cfg = c;
            sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            try { sock.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null); } catch (Exception) { }
            sock.Client.ReceiveTimeout = 500;
            var t = new Thread(Listen);
            t.IsBackground = true;
            t.Start();
        }

        public bool On { get { return state == 2; } }

        /// <summary>Ask for audio routing if wanted and not on; at most once every 3 seconds.</summary>
        public void Ensure()
        {
            if (!cfg.AudioHaptics || state == 2 || state == -1) return;
            if (lastAsk.IsRunning && lastAsk.Elapsed.TotalSeconds < 3) return;
            string p = Logic.HapticsRoutePacket(cfg, AppId);
            if (p == null) return;
            state = 1; lastAsk.Restart();
            byte[] b = Encoding.ASCII.GetBytes(p);
            try { sock.Send(b, b.Length, "127.0.0.1", cfg.DsxPort); } catch (Exception) { }
        }

        /// <summary>A release resets the controller (ending the routing), or DSX went away: ask again next time.</summary>
        public void Lost() { if (state > 0) state = 0; lastAsk.Reset(); }

        void Say(string s) { if (s != said) { Console.WriteLine(s); said = s; } }

        void Listen()
        {
            var json = new JavaScriptSerializer();
            while (true)
            {
                byte[] data;
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                try { data = sock.Receive(ref from); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { return; }
                if (!IPAddress.IsLoopback(from.Address) || from.Port != cfg.DsxPort) continue;
                Dictionary<string, object> reply;
                try { reply = json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(data)); }
                catch (Exception) { continue; }
                if (reply == null) continue;
                string o = Logic.HapticsOutcome(reply);
                if (o == "on") { state = 2; Say("Audio haptics on at " + cfg.HapticsGain + "%: the game's sound now drives the controller's haptics."); }
                else if (o == "old") { state = -1; Say("This DSX does not offer mod haptics yet (DSX 3 Beta 3 or later). Triggers work; audio haptics set in your DSX profile still work."); }
                else if (o == "retry") { if (state == 1) state = 0; }
                else
                {
                    state = -1;
                    string code = o.Substring("refused:".Length);
                    Say("DSX did not turn on audio haptics (" + code + ")." + (code.StartsWith("Unsupported") ? " Check the game is in DSX's Installed Games, and that over Bluetooth you have DSX+." : "")
                        + (code.StartsWith("DisabledByUser") ? " Mod haptics are off in DSX (Settings > Networking > Mod system)." : "") + " The triggers are not affected.");
                }
            }
        }
    }

    /// <summary>Finds a supported game among running programs, applying the safety rules, and reads its values.</summary>
    class GameReader
    {
        readonly List<Profile> profiles;
        IntPtr h = IntPtr.Zero;
        long baseAddr = 0;
        int pid = 0;
        public int Pid { get { return pid; } }
        public Profile Current = null;
        readonly Dictionary<string, long> starts = new Dictionary<string, long>();
        public string Problem = "";
        readonly HashSet<int> refused = new HashSet<int>();     // pids already refused this run: say it once

        public GameReader(List<Profile> p) { profiles = p; }

        byte[] Read(long addr, int n)
        {
            var buf = new byte[n];
            IntPtr got;
            if (Native.ReadProcessMemory(h, new IntPtr(addr), buf, new IntPtr(n), out got) && got.ToInt64() == n) return buf;
            return null;
        }

        /// <summary>The safety check over all running programs: a community client, or a blocked (multiplayer)
        /// program of any profile, means nothing is read. Returns the reason, or "" when clear.</summary>
        public string Blocker()
        {
            foreach (var p in Process.GetProcesses())
            {
                string n = p.ProcessName;
                p.Dispose();
                if (Logic.IsCommunityClient(n)) return "A community multiplayer client (" + n + ") is running, so CoDTriggers reads nothing.";
                foreach (var pr in profiles)
                    if (pr.IsBlocked(n)) return pr.Name + "'s multiplayer program (" + n + ") is running, so CoDTriggers reads nothing.";
            }
            // a community client loaded into the attached game after CoDTriggers found it
            if (h != IntPtr.Zero)
            {
                List<string> mods = Native.ModuleNames(h);
                if (mods != null)
                    foreach (string mn in mods)
                        if (Logic.IsCommunityModule(mn))
                        {
                            if (pid != 0) refused.Add(pid);
                            return "A community client's module (" + mn + ") is loaded into the game, so CoDTriggers reads nothing.";
                        }
            }
            return "";
        }

        public bool Attach()
        {
            Problem = "";
            string block = Blocker();
            if (block != "") { Problem = block; return false; }
            foreach (var pr in profiles)
                foreach (string exe in pr.Allowed)
                    foreach (var p in Process.GetProcessesByName(exe))
                    {
                        using (p)
                        {
                            if (refused.Contains(p.Id)) continue;
                            if (!pr.Enabled) { refused.Add(p.Id); Problem = pr.Name + " found, but its profile is switched off (" + pr.Status + "). Triggers stay on your DSX profile."; continue; }
                            if (!pr.Ready) { refused.Add(p.Id); Problem = pr.Name + " found, but its memory is not mapped yet (" + pr.Status + "). Triggers stay on your DSX profile."; continue; }
                            h = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ, false, p.Id);
                            if (h == IntPtr.Zero) { Problem = "Found " + pr.Name + " but cannot inspect it yet. If the game runs as administrator, run CoDTriggers as administrator too."; continue; }
                            // a game that has already exited can stay listed for a few seconds while its last handles
                            // close: skip it quietly, or it would be "found" and "closed" over and over as it shuts down
                            uint exitCode;
                            if (!Native.GetExitCodeProcess(h, out exitCode) || exitCode != 259) { Native.CloseHandle(h); h = IntPtr.Zero; continue; }
                            try { baseAddr = p.MainModule.BaseAddress.ToInt64(); }
                            catch (Exception) { Native.CloseHandle(h); h = IntPtr.Zero; Problem = "Found " + pr.Name + " but cannot inspect it yet. If the game runs as administrator, run CoDTriggers as administrator too."; continue; }
                            // community clients loaded into the game: every module, 32-bit games' DLLs included; a list
                            // that cannot be read counts as "not yet" (nothing is read until it can be checked)
                            List<string> modNames = Native.ModuleNames(h);
                            if (modNames == null) { Native.CloseHandle(h); h = IntPtr.Zero; Problem = "Found " + pr.Name + " but cannot inspect it yet. If the game runs as administrator, run CoDTriggers as administrator too."; continue; }
                            foreach (string mn in modNames)
                                if (Logic.IsCommunityModule(mn))
                                {
                                    Native.CloseHandle(h); h = IntPtr.Zero;
                                    refused.Add(p.Id);
                                    Problem = pr.Name + " is running with a community client's module (" + mn + "), so CoDTriggers will not read it.";
                                    goto next;
                                }
                            Current = pr; pid = p.Id; starts.Clear(); found.Clear();
                            if (!ResolveStarts()) { Detach(); refused.Add(pid); Problem = "This " + pr.Name + " build is not supported (a code pattern was not found)."; continue; }
                            return true;
                        }
                    next:;
                    }
            return false;
        }

        /// <summary>Works out each field's start address once per attach.</summary>
        bool ResolveStarts()
        {
            modeStart = 0; modeListOk = false; modeListAge.Reset();
            if (Current.ModeCheck != null)
            {
                if (Current.ModeCheck.ModuleOffset >= 0) modeStart = baseAddr + Current.ModeCheck.ModuleOffset;
                else { modeStart = FindPattern(Current.ModeCheck); if (modeStart == 0) return false; }
            }
            foreach (var kv in Current.Fields)
            {
                Field f = kv.Value;
                if (f.ModuleOffset >= 0) { starts[kv.Key] = baseAddr + f.ModuleOffset; continue; }
                long s = FindPattern(f);
                if (s == 0) return false;
                starts[kv.Key] = s;
            }
            return true;
        }

        long FindPattern(Field f)
        {
            byte[] hdr = Read(baseAddr, 0x1000);
            if (hdr == null) return 0;
            int pe = BitConverter.ToInt32(hdr, 0x3C);
            if (pe < 0 || pe > 0xE00) return 0;
            int nsec = BitConverter.ToUInt16(hdr, pe + 6), opt = BitConverter.ToUInt16(hdr, pe + 20);
            for (int s = 0; s < nsec && pe + 24 + opt + s * 40 + 40 <= hdr.Length; s++)
            {
                int o = pe + 24 + opt + s * 40;
                if ((BitConverter.ToUInt32(hdr, o + 36) & 0x20000000) == 0) continue;     // code sections only
                int va = BitConverter.ToInt32(hdr, o + 12), vsize = BitConverter.ToInt32(hdr, o + 8);
                for (long off = 0; off < vsize; off += 0x400000)
                {
                    int n = (int)Math.Min(0x400000 + 64, vsize - off);
                    byte[] chunk = Read(baseAddr + va + off, n);
                    if (chunk == null) continue;
                    int i = Logic.Find(chunk, f.Pattern);
                    if (i < 0) continue;
                    int operand = BitConverter.ToInt32(chunk, i + f.OperandAt);
                    long at = baseAddr + va + off + i + f.OperandAt;
                    return f.RipRelative ? at + f.RipEnd + operand : (long)(uint)operand;
                }
            }
            return 0;
        }

        long modeStart = 0;
        bool modeListOk = false;
        readonly System.Diagnostics.Stopwatch modeListAge = new System.Diagnostics.Stopwatch();
        public int ActiveSlot = -1;

        /// <summary>For profiles with player slots: the first slot whose weapon is a real weapon (2 or more: 0 is
        /// "none" and 1 "defaultweapon" in every weapon list), or -1.</summary>
        public void UpdateSlot()
        {
            ActiveSlot = -1;
            if (Current == null || Current.SlotCount == 0) return;
            long addr;
            if (!starts.TryGetValue("weapon", out addr)) return;
            for (int k = 0; k < Current.SlotCount; k++)
            {
                byte[] b = Read(addr + Current.SlotFirst + k * Current.SlotStride, 4);
                int wv = b == null ? 0 : BitConverter.ToInt32(b, 0);
                if (wv >= 2 && wv < 4096) { ActiveSlot = k; return; }     // beyond any weapon list: other data
            }
        }

        /// <summary>True when the profile needs no mode check, or its check reads a name ending with the suffix.
        /// Anything unreadable is false, so the safe answer is always "do not read".</summary>
        public bool ModeOk()
        {
            if (Current == null) return false;
            if (Current.ModeCheck == null) return !Current.NeedsModeCheck;
            Field f = Current.ModeCheck;
            long addr = modeStart;
            if (addr == 0) return false;
            if (Current.ModeRequire != null)
            {
                // the whole list in one read, re-read at most every 250 ms (a mode change always passes a load screen)
                if (modeListOk && modeListAge.IsRunning && modeListAge.ElapsedMilliseconds < 250) return true;
                byte[] list = Read(addr, (int)(Current.ModeListStride * Current.ModeListCount));
                modeListOk = list != null && Logic.ZoneListOk(list, (int)Current.ModeListStride, Current.ModeListCount, Current.ModeRequire, Current.ModeRefuse);
                modeListAge.Restart();
                return modeListOk;
            }
            int ptr = Current.Bits / 8;
            for (int i = 0; i < f.Chain.Length - 1; i++)
            {
                byte[] p = Read(addr + f.Chain[i], ptr);
                if (p == null) return false;
                addr = ptr == 8 ? BitConverter.ToInt64(p, 0) : BitConverter.ToUInt32(p, 0);
                if (addr == 0) return false;
            }
            if (f.Chain.Length > 0) addr += f.Chain[f.Chain.Length - 1];
            byte[] s = Read(addr, 64);
            if (s == null) return false;
            int end = Array.IndexOf(s, (byte)0);
            if (end <= 0) return false;
            return Logic.EndsWithMode(Encoding.ASCII.GetString(s, 0, end), Current.ModeSuffix);
        }

        readonly Dictionary<string, bool> levelSeen = new Dictionary<string, bool>();
        readonly System.Diagnostics.Stopwatch levelAge = new System.Diagnostics.Stopwatch();

        /// <summary>Whether the level's weapon table (the one weapon_class is read through, 64-bit games) holds a weapon
        /// of exactly this name; looked up at most every 3 seconds.</summary>
        public bool LevelHasWeapon(string name)
        {
            if (!levelAge.IsRunning || levelAge.ElapsedMilliseconds >= 3000) { levelSeen.Clear(); levelAge.Restart(); }
            bool levelHas;
            if (levelSeen.TryGetValue(name, out levelHas)) return levelHas;
            levelSeen[name] = false;
            Field f;
            long addr;
            if (Current == null || Current.Bits != 64 || !Current.Fields.TryGetValue("weapon_class", out f) || f.IndexStride != 8 || !starts.TryGetValue("weapon_class", out addr)) return false;
            byte[] table = Read(addr, 256 * 8);
            if (table == null) return false;
            byte[] want = Encoding.ASCII.GetBytes(name + "\0");
            for (int i = 1; i < 256 && !levelHas; i++)
            {
                long def = BitConverter.ToInt64(table, i * 8);
                byte[] p = def == 0 ? null : Read(def, 8);
                byte[] s = p == null ? null : Read(BitConverter.ToInt64(p, 0), want.Length);
                if (s == null) continue;
                levelHas = true;
                for (int j = 0; j < want.Length; j++) if (s[j] != want[j]) { levelHas = false; break; }
            }
            levelSeen[name] = levelHas;
            return levelHas;
        }

        long scriptRow = 0;
        readonly Stopwatch scriptLook = new Stopwatch();

        /// <summary>The first row of a script variable table whose low 24 bits at +8 are the wanted name and type, or -1;
        /// two different rows with that name count as not found (no guessing).</summary>
        public static int ScriptRow(byte[] table, int stride, uint name)
        {
            int found = -1;
            for (int i = 0; (i + 1) * stride <= table.Length; i++)
                if ((BitConverter.ToUInt32(table, i * stride + 8) & 0xFFFFFF) == name) { if (found >= 0) return -1; found = i; }
            return found;
        }

        /// <summary>The feel of the gun the level's script has picked (the profile's script_gun), or null. The variable's
        /// row moves when a level loads, so it is found by name, at most every 3 s, then checked at each read.</summary>
        public string ScriptGunFeel(Profile p)
        {
            if (p.ScriptWeapon == null || !LevelHasWeapon(p.ScriptWeapon)) { scriptRow = 0; return null; }
            byte[] r = scriptRow == 0 ? null : Read(scriptRow, 12);
            if (r == null || (BitConverter.ToUInt32(r, 8) & 0xFFFFFF) != p.ScriptName)
            {
                scriptRow = 0;
                if (scriptLook.IsRunning && scriptLook.ElapsedMilliseconds < 3000) return null;
                scriptLook.Restart();
                long start = starts["on_turret"] - p.Fields["on_turret"].ModuleOffset + p.ScriptTable;
                byte[] t = Read(start, p.ScriptStride * p.ScriptRows);
                int row = t == null ? -1 : ScriptRow(t, p.ScriptStride, p.ScriptName);
                if (row < 0) return null;
                scriptRow = start + (long)row * p.ScriptStride;
                r = Read(scriptRow, 12);
                if (r == null) return null;
            }
            int n = BitConverter.ToInt32(r, 0);
            return n >= 0 && n < p.ScriptFeels.Length ? p.ScriptFeels[n] : null;
        }

        /// <summary>A field read as a name (a plain pointer chain to a NUL-terminated ASCII string of up to 63
        /// characters), or null when unreadable, empty or not printable.</summary>
        public string NameOf(string name)
        {
            Field f;
            long addr;
            if (Current == null || !Current.Fields.TryGetValue(name, out f) || f.Type != "name" || !starts.TryGetValue(name, out addr)) return null;
            if (f.FindBytes > 0)
            {
                long at = Locate(name, f, addr);
                return at == 0 ? null : NameAt(f, at + f.FindThen);
            }
            if (f.IndexField != null)
            {
                double ix = Value(f.IndexField);
                if (double.IsNaN(ix)) return null;
                long i = (long)ix;
                if (f.IndexMask >= 0) i &= f.IndexMask;
                if (i < 0 || i > 0xFFFF) return null;
                addr += i * f.IndexStride;
            }
            return NameAt(f, addr);
        }

        readonly Dictionary<string, long> found = new Dictionary<string, long>();
        readonly Dictionary<string, System.Diagnostics.Stopwatch> findAge = new Dictionary<string, System.Diagnostics.Stopwatch>();

        /// <summary>For a field with a search (find): the address of its entry, or 0. The place found is kept while the
        /// label (and the check value) still read there; when it does not, the region is searched again, at most once
        /// a second per field (WWII and Black Ops III lay their HUD data out differently on every launch).</summary>
        long Locate(string name, Field f, long start)
        {
            long at;
            if (found.TryGetValue(name, out at))
            {
                byte[] lab = Read(at, 8);
                bool ok = lab != null && BitConverter.ToInt64(lab, 0) == f.FindValue;
                if (ok && f.FindCheckValue != -1)
                {
                    byte[] chk = Read(at + f.FindCheckAt, 8);
                    ok = chk != null && BitConverter.ToInt64(chk, 0) == f.FindCheckValue;
                }
                if (ok) return at;
                found.Remove(name);
            }
            System.Diagnostics.Stopwatch age;
            if (!findAge.TryGetValue(name, out age)) { age = new System.Diagnostics.Stopwatch(); findAge[name] = age; }
            if (age.IsRunning && age.ElapsedMilliseconds < 1000) return 0;
            age.Restart();
            byte[] region = Read(start, (int)f.FindBytes);
            if (region == null) return 0;
            long hit = Logic.FindEntry(region, f.FindValue, f.FindCheckAt, f.FindCheckValue);
            if (hit < 0) return 0;
            found[name] = start + hit;
            return start + hit;
        }

        /// <summary>The weapon's name through "weapon_name", a whole-number field holding the address of its text; used
        /// to give single weapons another category than their class (Black Ops: vorkuta_knife_sp is a rifle by class).</summary>
        public string WeaponText()
        {
            Field f;
            if (Current != null && Current.Fields.TryGetValue("weapon_name", out f) && f.Type == "name") return NameOf("weapon_name");
            double v = Value("weapon_name");
            if (double.IsNaN(v) || v == 0) return null;
            return Logic.AsciiName(Read((uint)(int)v, 64));
        }

        /// <summary>The name of the gun built into the vehicle the player is on: "vehicle_gun_name" is the text's place
        /// in the first vehicle definition, stepped by its index; null when the vehicle has no gun of its own.</summary>
        public string VehicleGunText()
        {
            Field f;
            long addr;
            if (Current == null || !Current.Fields.TryGetValue("vehicle_gun_name", out f) || f.IndexField == null || !starts.TryGetValue("vehicle_gun_name", out addr)) return null;
            double ix = Value(f.IndexField);
            if (double.IsNaN(ix) || ix < 0 || ix > 0xFFFF) return null;
            return Logic.AsciiName(Read(addr + (long)ix * f.IndexStride, 64));
        }

        string NameAt(Field f, long addr)
        {
            int ptr = Current.Bits / 8;
            for (int i = 0; i < f.Chain.Length - 1; i++)
            {
                byte[] p = Read(addr + f.Chain[i], ptr);
                if (p == null) return null;
                addr = ptr == 8 ? BitConverter.ToInt64(p, 0) : BitConverter.ToUInt32(p, 0);
                if (addr == 0) return null;
            }
            if (f.Chain.Length > 0) addr += f.Chain[f.Chain.Length - 1];
            return Logic.AsciiName(Read(addr, 64));
        }

        /// <summary>A field's value as a double, or NaN when unreadable or unmapped.</summary>
        public double Value(string name)
        {
            Field f;
            long addr;
            if (Current == null || !Current.Fields.TryGetValue(name, out f) || !starts.TryGetValue(name, out addr)) return double.NaN;
            if (f.Type == "name") return double.NaN;
            if (f.FindBytes > 0)
            {
                long at = Locate(name, f, addr);
                if (at == 0) return double.NaN;
                addr = at + f.FindThen;
            }
            if (f.PerPlayer)
            {
                if (Current.SlotCount == 0 || ActiveSlot < 0) return double.NaN;
                addr += Current.SlotFirst + ActiveSlot * Current.SlotStride;
            }
            if (f.IndexField != null)
            {
                double ix = Value(f.IndexField);
                if (double.IsNaN(ix)) return double.NaN;
                long i = (long)ix;
                if (f.IndexMask >= 0) i &= f.IndexMask;
                if (i < 0 || i > 0xFFFF) return double.NaN;
                if (f.IndexDeref)
                {
                    int ps = Current.Bits / 8;
                    byte[] p = Read(addr, ps);
                    if (p == null) return double.NaN;
                    addr = ps == 8 ? BitConverter.ToInt64(p, 0) : BitConverter.ToUInt32(p, 0);
                    if (addr == 0) return double.NaN;
                }
                addr += i * f.IndexStride;
            }
            if (f.MatchField != null)
            {
                double key = Value(f.MatchField);
                if (double.IsNaN(key)) return double.NaN;
                int found = -1;
                byte[] list = Read(baseAddr + f.MatchList, f.MatchStride * (f.MatchCount - 1) + 4);
                if (list == null) return double.NaN;
                for (int j = 0; j < f.MatchCount && found < 0; j++)
                    if (BitConverter.ToInt32(list, j * f.MatchStride) == (int)key) found = j;
                if (found < 0) return double.NaN;
                addr += found * f.ValueStride;
            }
            int ptr = Current.Bits / 8;
            for (int i = 0; i < f.Chain.Length - 1; i++)
            {
                byte[] p = Read(addr + f.Chain[i], ptr);
                if (p == null) return double.NaN;
                addr = ptr == 8 ? BitConverter.ToInt64(p, 0) : BitConverter.ToUInt32(p, 0);
                if (addr == 0) return double.NaN;
            }
            if (f.Chain.Length > 0) addr += f.Chain[f.Chain.Length - 1];
            byte[] b = Read(addr, f.Type == "u8" ? 1 : 4);
            if (b == null) return double.NaN;
            if (f.Type == "u8") return b[0];
            if (f.Type == "f32") return BitConverter.ToSingle(b, 0);
            int whole = BitConverter.ToInt32(b, 0);
            return f.HasNone && whole == f.NoneValue ? 0 : whole;
        }

        public bool Alive()
        {
            uint code;
            return h != IntPtr.Zero && Native.GetExitCodeProcess(h, out code) && code == 259;
        }

        public void Detach()
        {
            if (h != IntPtr.Zero) Native.CloseHandle(h);
            h = IntPtr.Zero; Current = null; pid = 0;
        }
    }

    static class Program
    {
        const string Version = "1.1.0";
        static UdpClient udp = null;
        static Config cfg;
        static volatile bool stop = false, sending = false;
        static Native.CtrlHandler handler;
        static readonly object sendLock = new object();
        static int replies = 0;
        static string lastNotes = "";
        static long appId = 0;

        static void Raw(string state)
        {
            if (udp == null) return;
            byte[] b = Encoding.ASCII.GetBytes(Logic.Packet(cfg, state, appId));
            try { udp.Send(b, b.Length, "127.0.0.1", cfg.DsxPort); } catch (Exception) { }
        }

        static void StartListening()
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            try { udp.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null); } catch (Exception) { }
            udp.Client.ReceiveTimeout = 500;
            var t = new Thread(() =>
            {
                var json = new JavaScriptSerializer();
                while (!stop)
                {
                    byte[] data;
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    try { data = udp.Receive(ref from); }
                    catch (SocketException) { continue; }
                    catch (ObjectDisposedException) { return; }
                    if (!IPAddress.IsLoopback(from.Address) || from.Port != cfg.DsxPort) continue;
                    Interlocked.Increment(ref replies);
                    Dictionary<string, object> reply;
                    try { reply = json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(data)); }
                    catch (Exception) { continue; }
                    if (reply == null) continue;
                    string joined = string.Join("\n", Logic.ReplyNotes(reply));
                    if (joined == lastNotes) continue;
                    if (joined != "") Console.WriteLine(joined);
                    lastNotes = joined;
                }
            });
            t.IsBackground = true;
            t.Start();
            haptics = new HapticsLink(cfg);
        }

        static HapticsLink haptics = null;

        /// <summary>Send a feel and keep audio haptics asked for alongside it.</summary>
        static void Send(string state)
        {
            lock (sendLock)
            {
                if (stop && state != "unknown") return;
                Raw(state);
                if (state != "unknown")
                {
                    sending = true;
                    if (haptics != null) { haptics.AppId = appId; haptics.Ensure(); }
                }
            }
        }

        static void Release()
        {
            lock (sendLock)
            {
                if (sending && cfg != null) { Raw("unknown"); sending = false; }
                if (haptics != null) haptics.Lost();     // ResetToUserSettings also ends the mod's haptics
            }
        }

        static Bridge bridge = null;

        static bool OnCtrl(uint type)
        {
            lock (sendLock) { stop = true; }
            if (bridge != null) bridge.Stop();     // never leave a key or mouse button held down
            Release();
            return type <= 1;
        }

        static int Fail(string message)
        {
            Console.WriteLine(message);
            if (!Console.IsInputRedirected && !Console.IsOutputRedirected) { Console.WriteLine("Press Enter to close."); Console.ReadLine(); }
            return 2;
        }

        static List<Profile> LoadProfiles(string dir)
        {
            var list = new List<Profile>();
            string pd = Path.Combine(dir, "profiles");
            if (!Directory.Exists(pd)) throw new Exception("the profiles folder is missing beside CoDTriggers.exe");
            var ids = new HashSet<string>();
            foreach (string f in Directory.GetFiles(pd, "*.json"))
            {
                Profile p = Profile.Load(f);
                if (!ids.Add(p.Id)) throw new Exception(Path.GetFileName(f) + ": profile id \"" + p.Id + "\" is used twice");
                list.Add(p);
            }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        static int Main(string[] args)
        {
            Console.WriteLine("CoDTriggers " + Version + " - adaptive triggers for older Call of Duty campaigns through DSX (reads game memory only)");
            handler = OnCtrl;
            Native.SetConsoleCtrlHandler(handler, true);
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            List<Profile> profiles;
            try { cfg = Config.Load(Path.Combine(dir, "CoDTriggers.json")); profiles = LoadProfiles(dir); }
            catch (Exception e) { return Fail("Settings problem: " + e.Message); }
            string cmd = args.Length > 0 ? args[0] : "";
            try
            {
                if (cmd == "--selftest") return SelfTest(profiles);
                if (cmd == "--list")
                {
                    foreach (var p in profiles)
                        Console.WriteLine(string.Format("{0,-8} {1,-52} {2}", p.Id, p.Name, p.Ready ? "ready" : p.Enabled ? "not mapped yet" : "off") +
                            "\n         reads: " + string.Join(", ", p.Allowed) + (p.Blocked.Length > 0 ? "   never: " + string.Join(", ", p.Blocked) : "") +
                            (p.Modes != "" ? "\n         modes: " + p.Modes : "") + (p.Status != "" ? "\n         status: " + p.Status : ""));
                    return 0;
                }
                StartListening();
                if (cmd == "--test")
                {
                    cfg.Feels["test"] = new[] { new object[] { "OFF" }, new object[] { "FEEDBACK", 1, 8 } };
                    Send("test"); Console.WriteLine("R2 should now be stiff for 3 seconds: press it.");
                    for (int i = 0; i < 30 && !stop; i++) Thread.Sleep(100);
                    Console.WriteLine(replies > 0 ? "DSX answered." : "No answer from DSX on port " + cfg.DsxPort + ". Is DSX running with incoming UDP on?");
                    Release(); Console.WriteLine("Back to your own DSX profile.");
                    return 0;
                }
                if (cmd == "--try")
                {
                    if (args.Length < 2 || !cfg.Feels.ContainsKey(args[1]))
                        return Fail("Choose a feel to try: " + string.Join(", ", cfg.Feels.Keys));
                    Console.WriteLine("Holding the '" + args[1] + "' feel. Ctrl+C or close the window to stop.");
                    while (!stop) { Send(args[1]); for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100); }
                    Release();
                    return 0;
                }
                int secs = 0;
                if ((cmd == "--watch" || cmd == "--play") && (args.Length < 2 || !int.TryParse(args[1], out secs) || secs < 1))
                    return Fail("Use " + cmd + " SECONDS, for example " + cmd + " 30");
                if (cmd != "" && cmd != "--watch" && cmd != "--play") return Fail("Unknown option. Use --list, --test, --try FEEL, --watch SECONDS, --play SECONDS, --selftest or no option.");
                Run(new GameReader(profiles), cmd == "--watch" ? secs : 0, cmd == "--play" ? secs : 0);
                return 0;
            }
            catch (Exception e) { if (bridge != null) bridge.Stop(); Release(); return Fail("CoDTriggers stopped: " + e.Message); }
        }

        /// <summary>watchSeconds: print values only, send nothing. playSeconds: send feels, stop after that long
        /// (for tests). Neither: run until stopped.</summary>
        static void Run(GameReader game, int watchSeconds, int playSeconds)
        {
            bool watching = watchSeconds > 0;
            if (playSeconds > 0) watchSeconds = 0;
            Console.WriteLine(watching ? "Watching only (sends nothing) for " + watchSeconds + " s." : "Waiting for a supported game; sending to DSX on port " + cfg.DsxPort + ". Ctrl+C to stop.");
            string current = null, lastProblem = "";
            bool attached = false;
            bool weaponSeen = false;      // a weapon has been read since attaching (the front end is behind us)
            var since = Stopwatch.StartNew();
            var resend = Stopwatch.StartNew();
            var safety = Stopwatch.StartNew();
            var emptySince = new Stopwatch();
            while (!stop && (!watching || since.Elapsed.TotalSeconds < watchSeconds) && (playSeconds == 0 || since.Elapsed.TotalSeconds < playSeconds))
            {
                if (!attached)
                {
                    if (bridge != null) bridge.Clear();
                    if (game.Attach())
                    {
                        attached = true; weaponSeen = false; appId = game.Current.SteamAppId;
                        Console.WriteLine(game.Current.Name + " found; " + (watching ? "watching." : "triggers active."));
                    }
                    else
                    {
                        if (game.Problem != "" && game.Problem != lastProblem) { Console.WriteLine(game.Problem); lastProblem = game.Problem; }
                        for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
                    }
                    continue;
                }
                // re-check every 2 s that no multiplayer program or community client has started since
                if (safety.Elapsed.TotalSeconds >= 2)
                {
                    safety.Restart();
                    string block = game.Blocker();
                    if (block != "")
                    {
                        if (!watching) Release();
                        Console.WriteLine(block + " Triggers back on your DSX profile.");
                        game.Detach(); attached = false; current = null; lastProblem = block;
                        continue;
                    }
                }
                if (!game.Alive())
                {
                    if (!watching) Release();
                    Console.WriteLine(game.Current.Name + " closed; triggers back on your DSX profile. Waiting for a game.");
                    game.Detach(); attached = false; current = null; lastProblem = "";
                    continue;
                }
                Profile pr = game.Current;
                // the controller bridge presses keys only for a game whose profile asks for it, never while watching,
                // and (inside the bridge) only while that game's window is in front
                if (!watching && pr.Bridge != null)
                {
                    if (bridge == null) { bridge = new Bridge(); bridge.Start(); Console.WriteLine("Controller bridge on for " + pr.Name + ": it works the menus from your pad while the game's window is in front."); }
                    bridge.Target(pr.Bridge, game.Pid);
                }
                else if (bridge != null) bridge.Clear();
                // campaign-only check first: when it fails nothing else in the game is read this round
                if (!game.ModeOk())
                {
                    if (current != "unknown")
                    {
                        if (!watching) Release();
                        Console.WriteLine("Not in the campaign (mode check failed); reading nothing else, triggers on your DSX profile.");
                        current = "unknown";
                    }
                    for (int i = 0; i < 10 && !stop; i++) Thread.Sleep(100);
                    continue;
                }
                game.UpdateSlot();
                double wc = game.Value("weapon_class"), ft = game.Value("fire_type"), ads = game.Value("ads"), clip = game.Value("clip"), ig = game.Value("in_game");
                string cat = null, fire = null;
                // slot 0 of every weapon list is "none": no weapon in hand (loading, cutscene, menu), whatever its
                // definition's class field happens to read
                double wslot = game.Value("weapon");
                if (pr.Fields.ContainsKey("weapon") && (double.IsNaN(wslot) || wslot == 0)) wc = double.NaN;
                string wname = null;
                if (pr.ByName)
                {
                    // the weapon's name picks its category and fire type (an unknown name: the user's DSX profile)
                    wname = game.NameOf("weapon_class");
                    cat = Logic.ByName(pr.ClassNames, wname);
                    fire = Logic.ByName(pr.FireNames, wname);
                }
                if (!double.IsNaN(wc)) pr.ClassMap.TryGetValue((int)wc, out cat);
                if (!double.IsNaN(ft)) pr.FireMap.TryGetValue((int)ft, out fire);
                if (!pr.ByName && cat != null && pr.ClassNames.Count > 0) cat = Logic.ByName(pr.ClassNames, game.WeaponText()) ?? cat;
                // single weapons whose fire type the game's own value gets wrong
                if (!pr.ByName && cat != null && pr.FireNames.Count > 0) fire = Logic.ByName(pr.FireNames, game.WeaponText()) ?? fire;
                cat = Logic.Category(cat, fire, pr.AutoClasses);
                bool inGame = !pr.Fields.ContainsKey("in_game") || (!double.IsNaN(ig) && ig != 0);
                // a menu open (pause, options): the bridge switches to its menu buttons and the triggers go slack
                double im = game.Value("in_menu");
                bool inMenu = Logic.MenuOpen(im, pr.MenuValues);
                // no weapon in hand (front-end screens, the difficulty screen, the death screen, scripted walks): the
                // bridge keeps the gameplay keys (movement must never stop) and adds Enter and the arrows; Circle stays
                // crouch, so it never opens the pause menu
                bool noWeapon = pr.Fields.ContainsKey("in_menu") && pr.Fields.ContainsKey("weapon") && (double.IsNaN(wslot) || wslot == 0);
                // a menu-only bridge also counts the front end before any level as a menu: World at War's first main
                // menu after launch leaves the menu byte at 0, but its weapon list is still empty (class unreadable).
                // Only until the first weapon is read: inside a level, moments with no weapon in hand (cutscenes,
                // scripted scenes) also read unreadable, and there the pad must stay the game's own
                if (!double.IsNaN(wc)) weaponSeen = true;
                bool frontEnd = pr.Bridge != null && pr.Bridge.MenuOnly && !pr.ByName && pr.Fields.ContainsKey("weapon_class") && double.IsNaN(wc) && !weaponSeen;
                if (bridge != null) { bridge.Menu = inMenu || frontEnd; bridge.SoftMenu = !inMenu && noWeapon; }
                if (inMenu) inGame = false;
                double iv = game.Value("in_vehicle");
                // a passenger gets the feel of the weapon in hand (the boat's gun reads as an M60), or none without one
                // (a cutscene in a helicopter), never the driving feel; a gunner's magazine is ignored
                bool passenger = Logic.Passenger(iv, game.Value("vehicle_seat"));
                bool driving = Logic.Driving(iv, passenger, pr.VehicleWithoutWeapon, wslot);
                double vg = game.Value("vehicle_gun");
                string namedGun = passenger && cat == null && !double.IsNaN(vg) && vg != 0 && pr.VehicleGunNames.Count > 0
                    ? Logic.ByPart(pr.VehicleGunNames, game.VehicleGunText()) : null;
                if (namedGun != null) { cat = namedGun; fire = "auto"; }
                if (passenger && cat == null && pr.VehicleGunKind != null && !double.IsNaN(vg) && vg != 0
                    && (pr.VehicleGunMatch.Count == 0 || pr.VehicleGunMatch.Contains((long)vg))) { cat = pr.VehicleGunKind; fire = "semi"; }
                string gunFeel = null;
                // vg is the vehicle_gun reading
                if (passenger && !double.IsNaN(vg) && vg != 0 && !double.IsNaN(wslot) && wslot == 0)
                    pr.VehicleGunFeels.TryGetValue((long)vg, out gunFeel);
                // on a mounted gun (Black Ops II: the player holds no weapon there and in_vehicle reads as for a car):
                // the machine-gun feel, never the driving feel, and no magazine (turrets have none to empty)
                double ot = game.Value("on_turret");
                double rg = game.Value("on_remote_gun");     // a remote-controlled gun (Ghosts' A-10 strafe run)
                // a real mounted gun by a second marker, counted only with no weapon in hand (Modern Warfare 3, where on_turret
                // means attached to something: the AC-130, the mortar, the bike). It always has the machine-gun feel
                bool mounted = Logic.Mounted(game.Value("on_mounted_gun"), wslot);
                bool turret = mounted || (!double.IsNaN(ot) && ot != 0) || (!double.IsNaN(rg) && rg != 0) || cat == "turret";
                // the weapon flags' gun bit, except on the remote_gun, which has its own feel below
                double rs = game.Value("remote_state");
                if (!turret && Logic.GunInUse(rs, pr.GunMask, wslot)
                    && !(pr.RemoteFeel != null && Logic.RemoteOn(rs, pr.RemoteMask, pr.RemoteValue) && game.LevelHasWeapon(pr.RemoteWeapon))) turret = true;
                if (turret && !mounted && !double.IsNaN(wslot) && wslot == 0 && Array.Exists(pr.TurretIsVehicle, n => game.LevelHasWeapon(n))) { turret = false; driving = true; }
                // attached to something with the weapons put away and no gun in use (a scripted scene): slack, not a gun
                if (turret && !mounted && wslot == 0 && pr.HandsMask != 0 && Logic.RemoteOn(game.Value("remote_state"), pr.HandsMask, pr.HandsValue)) { turret = false; cat = "none"; }
                if (turret) { driving = false; cat = Logic.MountedKind(pr.VehicleMap, !double.IsNaN(ot) && ot != 0 ? game.Value("vehicle_type") : double.NaN); fire = "auto"; }
                int l2 = Pad.LeftTrigger();
                bool aiming = !double.IsNaN(ads) ? ads > 0.5 : (cfg.XInputAim && l2 > cfg.L2Threshold);
                int ammo = turret || passenger || double.IsNaN(clip) ? -1 : (int)clip;
                // an empty magazine counts only once it has read 0 for 150 ms: some games blink the value while
                // paused or switching, and a slack R2 for one frame would be felt as a glitch
                if (ammo == 0) { if (!emptySince.IsRunning) emptySince.Restart(); if (emptySince.ElapsedMilliseconds < 150) ammo = -1; }
                else emptySince.Reset();
                string state = inGame && driving ? "drive" : Logic.StateName(inGame, Logic.Kind(cat, fire), aiming, ammo);
                // Black Ops: the main menu firm, the pause menu slack. The main menu has no weapon in
                // hand (no level loaded); a pause menu inside a level keeps the weapon. Black Ops also reads as paused
                // when it is not the window in front, so a level left in the background is slack too, and
                // no in-front check is needed
                if (gunFeel != null && inGame) state = gunFeel;
                if (driving && inGame)
                    foreach (var lf in pr.VehicleLevelFeels) if (game.LevelHasWeapon(lf.Key)) { state = lf.Value; break; }
                if (turret && !mounted && inGame)
                    foreach (var lf in pr.MountedLevelFeels) if (game.LevelHasWeapon(lf.Key)) { state = aiming && cfg.Feels.ContainsKey(lf.Value + "_ads") ? lf.Value + "_ads" : lf.Value; break; }
                if (turret && !mounted && inGame && pr.ScriptWeapon != null)
                {
                    string sf = game.ScriptGunFeel(pr);
                    if (sf != null) state = aiming && cfg.Feels.ContainsKey(sf + "_ads") ? sf + "_ads" : sf;
                }
                if (pr.RemoteFeel != null && inGame && !turret && !driving && !double.IsNaN(wslot) && wslot == 0
                    && Logic.RemoteOn(game.Value("remote_state"), pr.RemoteMask, pr.RemoteValue) && game.LevelHasWeapon(pr.RemoteWeapon))
                    state = aiming && cfg.Feels.ContainsKey(pr.RemoteFeel + "_ads") ? pr.RemoteFeel + "_ads" : pr.RemoteFeel;
                if (pr.Buttons != null)
                {
                    XInputState ps;
                    bool padRead = Pad.State(out ps);
                    string bf = pr.Buttons.Update(turret && game.Value("vehicle_type") == pr.Buttons.Type, game.Value("game_clock"), padRead, ps.Buttons, since.ElapsedMilliseconds);
                    if (bf != null && inGame) state = aiming && cfg.Feels.ContainsKey(bf + "_ads") ? bf + "_ads" : bf;
                }
                if (inMenu && pr.MenuFeel != null)
                    state = !double.IsNaN(wslot) && wslot != 0 ? "none" : pr.MenuFeel;
                // and with such a profile nothing is handed back to the DSX profile while the game runs: whatever
                // CoDTriggers cannot place (cutscenes, loading, the main menu) gets this feel, the
                // base state in Black Ops
                if (state == "unknown" && pr.MenuFeel != null) state = pr.MenuFeel;
                if ((watching || playSeconds > 0) && state != current)
                    Console.WriteLine(string.Format("{0,6:F2} s  class={1} fire={2} ads={3} clip={4} in_game={5} L2={6} weapon={8} menu={9} front={10} vehicle_gun={11} -> {7}",
                        since.Elapsed.TotalSeconds, pr.ByName ? (wname ?? "?") : wc.ToString(CultureInfo.InvariantCulture), ft, ads, clip, ig, l2, state,
                        wslot, im, Bridge.GameInFront(game.Pid), passenger ? (game.VehicleGunText() ?? "-") : "-"));
                if (state != current || resend.Elapsed.TotalSeconds >= cfg.ResendSeconds)
                {
                    if (!watching)
                    {
                        if (state == "unknown") Release(); else Send(state);
                        if (state != current) Console.WriteLine("feel: " + state);
                    }
                    current = state; resend.Restart();
                }
                Thread.Sleep(1000 / cfg.PollHz);
            }
            if (bridge != null) bridge.Stop();
            if (attached) { if (!watching) Release(); game.Detach(); }
            Console.WriteLine(watching ? "Done watching." : "Stopped; triggers back on your DSX profile.");
        }

        static int SelfTest(List<Profile> profiles)
        {
            int pass = 0, fail = 0;
            Action<string, bool> check = (name, ok) => { if (ok) pass++; else fail++; Console.WriteLine((ok ? "PASS " : "FAIL ") + name); };
            var c = new Config();
            check("automatic rifle, SMG and MG buzz; semi and burst follow the fire type",
                Logic.Kind("rifle", "auto") == "auto" && Logic.Kind("smg", null) == "auto" && Logic.Kind("mg", "auto") == "auto"
                && Logic.Kind("rifle", "semi") == "semi" && Logic.Kind("rifle", "burst") == "burst" && Logic.Kind("pistol", "auto") == "pistol");
            check("states: aiming, empty magazine, no weapon, not in game",
                Logic.StateName(true, "auto", true, 30) == "auto_ads" && Logic.StateName(true, "semi", false, 0) == "empty"
                && Logic.StateName(true, "sniper", true, 0) == "empty_ads" && Logic.StateName(true, "none", true, 5) == "none"
                && Logic.StateName(false, "auto", false, 30) == "unknown" && Logic.StateName(true, null, false, 30) == "unknown"
                && Logic.StateName(true, "grenade", false, 0) == "grenade" && Logic.StateName(true, "auto", false, -1) == "auto");
            bool allValid = true;
            foreach (var kv in c.Feels) { try { Logic.Packet(c, kv.Key, 0); } catch (Exception) { allValid = false; } }
            check("every default feel is a DSX 3 mode within its ranges", allValid);
            bool covered = true;
            foreach (string k in new[] { "auto", "burst", "semi", "pistol", "shotgun", "sniper", "cannon", "launcher", "grenade", "none", "empty" })
                covered &= c.Feels.ContainsKey(k) && (k == "none" || c.Feels.ContainsKey(k + "_ads"));
            covered &= c.Feels.ContainsKey("drive");
            check("every state the logic can produce has a feel", covered);
            check("auto message: L2 feedback, R2 full-strength vibration, named mod and game",
                Logic.Packet(c, "auto", 10090) == "{\"ModId\":\"CoDTriggers\",\"AppId\":10090,\"Diagnostics\":true,\"instructions\":["
                + "{\"type\":1,\"parameters\":[0,1,21,1,6]},{\"type\":1,\"parameters\":[0,2,23,2,8,14]}]}");
            bool strong = true;
            foreach (var kv in c.Feels)
                foreach (object[] side in kv.Value)
                {
                    string m = (string)side[0];
                    if (m == "WEAPON" || m == "VIBRATION") strong &= Convert.ToInt32(side[m == "WEAPON" ? 3 : 2]) == 8;
                }
            check("every weapon and vibration feel at full strength (8)", strong);
            check("haptics: game sound routed at full strength and full band; no game id, no routing",
                Logic.HapticsRoutePacket(c, 209650) == "{\"ModId\":\"CoDTriggers\",\"AppId\":209650,\"Diagnostics\":true,\"instructions\":[{\"type\":10,\"parameters\":[0,2,100,0]}]}"
                && Logic.HapticsRoutePacket(c, 0) == null && c.AudioHaptics && c.HapticsGain == 100 && c.HapticsBand == 0);
            Func<string, string> outcome = s => Logic.HapticsOutcome(new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s));
            check("haptics replies: taken, old DSX, busy, refused",
                outcome("{\"Diagnostics\":[]}") == "on" && outcome("{\"Status\":\"x\"}") == "old"
                && outcome("{\"Diagnostics\":[{\"Code\":\"InvalidInstruction\"}]}") == "old"
                && outcome("{\"Diagnostics\":[{\"Code\":\"RateLimited\"}]}") == "retry"
                && outcome("{\"Diagnostics\":[{\"Code\":\"Unsupported\",\"Message\":\"m\"}]}") == "refused:Unsupported: m");
            check("no store id (Battle.net game): AppId left out", Logic.Packet(c, "semi", 0).StartsWith("{\"ModId\":\"CoDTriggers\",\"Diagnostics\""));
            check("unknown hands the controller back", Logic.Packet(c, "unknown", 0).EndsWith("{\"type\":7,\"parameters\":[0]}]}"));
            Func<object[], bool> refused = side =>
            {
                var cx = new Config(); cx.Feels["auto"] = new[] { side, new object[] { "OFF" } };
                try { Logic.Packet(cx, "auto", 0); return false; } catch (Exception) { return true; }
            };
            check("DSX 3 ranges and counts enforced", refused(new object[] { "FEEDBACK", 0, 3 }) && refused(new object[] { "WEAPON", 2, 9, 4 })
                && refused(new object[] { "VIBRATION", 1, 8, 41 }) && refused(new object[] { "Resistance", 1, 2 }) && !refused(new object[] { "WEAPON", 7, 8, 1 }));
            check("pattern parsing and finding with wildcards", Logic.Find(new byte[] { 0, 0x8B, 0x0D, 9, 9, 9, 9, 0x85 }, Logic.ParsePattern("8B 0D ?? ?? ?? ?? 85", "t")) == 1);
            bool badPattern = false;
            try { Logic.ParsePattern("?? 0D 11 22", "t"); } catch (Exception) { badPattern = true; }
            check("a pattern starting with a wildcard is refused", badPattern);
            check("community clients and their modules are recognised",
                Logic.IsCommunityClient("plutonium-bootstrapper-win32") && Logic.IsCommunityClient("IW4x") && !Logic.IsCommunityClient("CoDWaW")
                && Logic.IsCommunityModule("Plutonium.dll") && Logic.IsCommunityModule("t7x.dll") && !Logic.IsCommunityModule("d3d9.dll"));
            check("read rights only", (Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ) == 0x410);
            check("port file", Logic.PortFromText("6970\r\n") == 6970 && Logic.PortFromText("x") == -1 && Logic.PortFromText("0") == -1);
            // the shipped profiles
            check("profiles load: " + profiles.Count, profiles.Count >= 11);
            bool safe = true, sharedOff = true;
            foreach (var p in profiles)
            {
                foreach (string a in p.Allowed) safe &= !a.ToLowerInvariant().Contains("mp");
                if (p.Id == "bo3" || p.Id == "iw") sharedOff &= !p.Enabled;
            }
            check("no profile allows a multiplayer program", safe);
            bool sharedSafe = true;
            foreach (var p in profiles)
            {
                if (p.Id == "bo3") sharedSafe &= p.NeedsModeCheck && (!p.Enabled || (p.ModeCheck != null && p.ModeSuffix == "_cp"));
                if (p.Id == "iw") sharedSafe &= p.NeedsModeCheck && (!p.Enabled || (p.ModeCheck != null && p.ModeRequire == "common_sp"
                    && Array.IndexOf(p.ModeRefuse, "common_mp") >= 0 && Array.IndexOf(p.ModeRefuse, "common_cp") >= 0));
            }
            check("single-program games (BO3, Infinite Warfare) need a campaign check, and run only with one", sharedSafe);
            check("mode check: campaign names pass, Zombies, multiplayer and junk do not",
                Logic.EndsWithMode("defaultweapon_cp", "_cp") && !Logic.EndsWithMode("defaultweapon_zm", "_cp")
                && !Logic.EndsWithMode("defaultweapon_mp", "_cp") && !Logic.EndsWithMode("", "_cp") && !Logic.EndsWithMode("x\u0001_cp", "_cp")
                && !Logic.EndsWithMode("defaultweapon_CP", "_cp"));
            {
                Func<string[], byte[]> zones = names =>
                {
                    var b = new byte[names.Length * 32];
                    for (int k = 0; k < names.Length; k++) { var s = Encoding.ASCII.GetBytes(names[k]); Array.Copy(s, 0, b, k * 32, Math.Min(s.Length, 31)); }
                    return b;
                };
                string[] refuse = { "common_mp", "common_cp" };
                check("zone check: campaign passes; multiplayer, Zombies, a stale campaign slot and junk do not",
                    Logic.ZoneListOk(zones(new[] { "code_pre_gfx", "europa", "", "global_sp", "common_sp" }), 32, 5, "common_sp", refuse)
                    && !Logic.ZoneListOk(zones(new[] { "code_pre_gfx", "mp_frontier", "common_mp" }), 32, 3, "common_sp", refuse)
                    && !Logic.ZoneListOk(zones(new[] { "code_pre_gfx", "cp_zmb", "common_cp" }), 32, 3, "common_sp", refuse)
                    && !Logic.ZoneListOk(zones(new[] { "common_mp", "mp_frontier", "common_sp" }), 32, 3, "common_sp", refuse)
                    && !Logic.ZoneListOk(zones(new[] { "common_sp_x", "xcommon_sp", "Common_sp" }), 32, 3, "common_sp", refuse)
                    && !Logic.ZoneListOk(zones(new[] { "europa", "global_sp" }), 32, 2, "common_sp", refuse)
                    && !Logic.ZoneListOk(null, 32, 2, "common_sp", refuse));
            }
            var nocheck = new Profile(); nocheck.Enabled = true; nocheck.NeedsModeCheck = true; nocheck.Fields["weapon_class"] = new Field(); nocheck.ClassMap[0] = "rifle";
            check("a profile that needs a mode check is not ready without one", !nocheck.Ready);
            var bo2 = profiles.Find(p => p.Id == "bo2");
            check("Black Ops II: campaign allowed, multiplayer and Zombies blocked", bo2 != null && bo2.IsAllowed("t6sp") && bo2.IsBlocked("t6mp") && bo2.IsBlocked("t6zm"));
            // weapons picked by name (WWII)
            var byName = new List<KeyValuePair<string, string>> {
                new KeyValuePair<string, string>("kar98_sp", "rifle"), new KeyValuePair<string, string>("kar98_sp_sniper", "sniper"),
                new KeyValuePair<string, string>("m1911_sp", "pistol") };
            check("names: the longest whole-part prefix wins; partial words and unknown names match nothing",
                Logic.ByName(byName, "kar98_sp") == "rifle" && Logic.ByName(byName, "kar98_sp_sniper") == "sniper"
                && Logic.ByName(byName, "KAR98_SP_bayonet") == "rifle" && Logic.ByName(byName, "m1911_sp_onehand_r") == "pistol" && Logic.ByName(byName, "kar98_sp+bipod_sp") == "rifle"
                && Logic.ByName(byName, "kar98_spx") == null && Logic.ByName(byName, "mp40_sp") == null && Logic.ByName(byName, null) == null);
            check("names: only short printable text is read as a name",
                Logic.AsciiName(Encoding.ASCII.GetBytes("m1garand_sp\0junk")) == "m1garand_sp" && Logic.AsciiName(new byte[] { 0, 65 }) == null
                && Logic.AsciiName(new byte[] { 0x6d, 0x01, 0 }) == null && Logic.AsciiName(new byte[70]) == null && Logic.AsciiName(null) == null);
            var ww2 = profiles.Find(p => p.Id == "ww2");
            check("WWII: weapons picked by name, campaign allowed, multiplayer blocked",
                ww2 != null && ww2.ByName && ww2.Ready && ww2.IsAllowed("s2_sp64_ship") && ww2.IsBlocked("s2_mp64_ship")
                && Logic.Kind(Logic.ByName(ww2.ClassNames, "m1garand_sp"), Logic.ByName(ww2.FireNames, "m1garand_sp")) == "semi"
                && Logic.Kind(Logic.ByName(ww2.ClassNames, "thompson_sp_grip_extended_mag"), Logic.ByName(ww2.FireNames, "thompson_sp_grip_extended_mag")) == "auto"
                && Logic.Kind(Logic.ByName(ww2.ClassNames, "m1911_sp"), null) == "pistol"
                && Logic.Kind(Logic.ByName(ww2.ClassNames, "kar98_sp_sniper"), null) == "sniper");
            {
                // an entry search: label 0x3dfcc1 with type 6 eight bytes on; a same label with the wrong type is skipped
                var reg = new byte[0x60];
                BitConverter.GetBytes(0x3dfcc1L).CopyTo(reg, 0x10); BitConverter.GetBytes(3L).CopyTo(reg, 0x18);
                BitConverter.GetBytes(0x3dfcc1L).CopyTo(reg, 0x38); BitConverter.GetBytes(6L).CopyTo(reg, 0x40);
                Field wf;
                check("names: an entry is found by its label and type, wherever it sits",
                    Logic.FindEntry(reg, 0x3dfcc1, 8, 6) == 0x38 && Logic.FindEntry(reg, 0x3dfcc1, 8, -1) == 0x10 && Logic.FindEntry(reg, 0x1234, 8, 6) == -1
                    && Logic.FindEntry(reg, 0x3dfcc1, 0x30, 6) == 0x10 && Logic.FindEntry(reg, 0x3dfcc1, 0x58, 6) == -1
                    && ww2 != null && ww2.Fields.TryGetValue("weapon_class", out wf) && wf.FindBytes > 0 && wf.FindValue == 0x3dfcc1);
            }
            var bo2p = profiles.Find(p => p.Id == "bo2");
            check("Black Ops II: a turret value and a vehicle value are mapped (the turret wins over the car)",
                bo2p != null && bo2p.Fields.ContainsKey("on_turret") && bo2p.Fields.ContainsKey("in_vehicle") && bo2p.Fields.ContainsKey("clip") && bo2p.Fields["clip"].MatchField == null);
            var bo1p = profiles.Find(p => p.Id == "bo1");
            check("Black Ops: a vehicle's passenger or gunner is not driving; a seat left over on foot counts for nothing",
                bo1p != null && bo1p.Fields.ContainsKey("vehicle_seat") && Logic.Passenger(1, 5) && !Logic.Passenger(1, 0)
                && !Logic.Passenger(0, 5) && !Logic.Passenger(1, double.NaN));
            check("Black Ops: the main menu holds both triggers firm (the driving feel)",
                bo1p != null && bo1p.MenuFeel == "drive" && bo1p.Fields.ContainsKey("in_menu"));
            check("Black Ops: a menu-only bridge (right stick cursor only: no R2 click, no menu buttons of its own)",
                bo1p != null && bo1p.Bridge != null && bo1p.Bridge.MenuOnly && bo1p.Bridge.R2 == null && bo1p.Bridge.L2 == null && Array.TrueForAll(bo1p.Bridge.MenuTap, t => t == null));
            string boatFeel;
            check("Black Ops: the armoured boat (not the SR-71 operator screen) fires the machine gun on R2 and rockets on L2",
                bo1p != null && bo1p.VehicleGunFeels.Count == 1 && bo1p.VehicleGunFeels.TryGetValue(0xb600b6, out boatFeel) && boatFeel == "mg_rockets"
                && Logic.DefaultFeels()["mg_rockets"][0][0].Equals("FEEDBACK") && Logic.DefaultFeels()["mg_rockets"][1][0].Equals("VIBRATION"));
            check("Black Ops: the motorcycle's built-in gun is a shotgun",
                bo1p != null && bo1p.VehicleGunKind == "shotgun" && bo1p.Fields.ContainsKey("vehicle_gun") && Logic.Kind(bo1p.VehicleGunKind, "semi") == "shotgun"
                && bo1p.VehicleGunMatch.Contains(0xe100e1) && !bo1p.VehicleGunMatch.Contains(0x130013));
            check("Black Ops: a vehicle's own machine gun or minigun buzzes by its name; an unnamed gun is left alone",
                bo1p != null && bo1p.Fields.ContainsKey("vehicle_gun_name") && bo1p.Fields.ContainsKey("vehicle_def") && bo1p.Fields.ContainsKey("vehicle_ent")
                && Logic.Kind(Logic.ByPart(bo1p.VehicleGunNames, "gaz66_heavy_machinegun"), "auto") == "auto" && Logic.Kind(Logic.ByPart(bo1p.VehicleGunNames, "huey_minigun_gunner"), "auto") == "auto"
                && Logic.ByPart(bo1p.VehicleGunNames, "motorcycle_shotgun") == null && Logic.ByPart(bo1p.VehicleGunNames, null) == null);
            check("Black Ops: the Vorkuta knife is melee by name, other weapons keep their class",
                bo1p != null && bo1p.Fields.ContainsKey("weapon_name") && Logic.ByName(bo1p.ClassNames, "vorkuta_knife_sp") == "melee"
                && Logic.ByName(bo1p.ClassNames, "creek_knife_sp") == "melee" && Logic.ByName(bo1p.ClassNames, "rebirth_hatchet_sp") == "melee"
                && Logic.ByName(bo1p.ClassNames, "karambit_knife_sp") == "melee" && Logic.ByName(bo1p.ClassNames, "rebirth_hands_sp") == "melee"
                && Logic.ByName(bo1p.ClassNames, "interrogation_hands_sp") == "melee" && Logic.ByName(bo1p.ClassNames, "interrogation_hands_nosway_sp") == "melee" && Logic.ByName(bo1p.ClassNames, "ak47_sp") == null);
            var mw3v = profiles.Find(p => p.Id == "mw3");
            check("Modern Warfare 3: the harbour level's underwater bike gets the driving feel, not the turret's",
                mw3v != null && mw3v.TurretIsVehicle.Length == 1 && mw3v.TurretIsVehicle[0] == "mp5_silencer_reflex_harbor" && mw3v.Fields.ContainsKey("on_turret"));
            check("Modern Warfare 3: an automatic pistol (G18) or shotgun (AA-12) feels automatic, single-shot ones keep their own feel",
                mw3v != null && Logic.Kind(Logic.Category("pistol", "auto", mw3v.AutoClasses), "auto") == "auto"
                && Logic.Kind(Logic.Category("shotgun", "auto", mw3v.AutoClasses), "auto") == "auto"
                && Logic.Kind(Logic.Category("pistol", "semi", mw3v.AutoClasses), "semi") == "pistol" && Logic.Kind(Logic.Category("shotgun", "semi", mw3v.AutoClasses), "semi") == "shotgun"
                && Logic.Category("pistol", "auto", new string[0]) == "pistol");
            check("Modern Warfare 3: the menu byte means a menu at 1, not at 0 or 2 (2 was seen in play)",
                mw3v != null && Logic.MenuOpen(1, mw3v.MenuValues) && !Logic.MenuOpen(0, mw3v.MenuValues) && !Logic.MenuOpen(2, mw3v.MenuValues)
                && Logic.MenuOpen(2, new HashSet<int>()) && !Logic.MenuOpen(double.NaN, mw3v.MenuValues));
            check("Modern Warfare 3: the mortar level's mounted weapon gets the cannon feel",
                mw3v != null && mw3v.MountedLevelFeels.Exists(k => k.Key == "m14ebr_scoped_silenced_warlord" && k.Value == "cannon"));
            byte[] sv = new byte[4 * 24];
            BitConverter.GetBytes(2).CopyTo(sv, 48); BitConverter.GetBytes(0x0106737Fu).CopyTo(sv, 56);
            bool oneRow = GameReader.ScriptRow(sv, 24, 0x06737F) == 2 && GameReader.ScriptRow(sv, 24, 0x067380) == -1;
            BitConverter.GetBytes(0x0006737Fu).CopyTo(sv, 8);
            check("Modern Warfare 3: the AC-130's 105, 40 and 25 feel like a cannon, a launcher and a machine gun; its row is found by name, never guessed",
                mw3v != null && string.Join(",", mw3v.ScriptFeels) == "cannon,launcher,auto" && mw3v.ScriptWeapon == "ac130_105mm" && mw3v.ScriptName == 0x06737F
                && oneRow && GameReader.ScriptRow(sv, 24, 0x06737F) == -1);
            check("Modern Warfare 3: a ground turret counts by its own marker, only with no weapon in hand",
                mw3v != null && mw3v.Fields.ContainsKey("on_mounted_gun") && Logic.Mounted(0x57, 0) && !Logic.Mounted(0x57, 15) && !Logic.Mounted(0, 0)
                && !Logic.Mounted(double.NaN, 0) && !Logic.Mounted(0x57, double.NaN));
            check("Modern Warfare 3: the fixed, always-scoped sniper rifle has the sniper break on R2 and a slack L2",
                mw3v != null && mw3v.RemoteFeel == "sniper_fixed" && mw3v.RemoteWeapon == "rsass_bipod_stand" && mw3v.Fields.ContainsKey("remote_state")
                && Logic.RemoteOn(0x400a0, mw3v.RemoteMask, mw3v.RemoteValue) && Logic.RemoteOn(0x400b4, mw3v.RemoteMask, mw3v.RemoteValue)
                && !Logic.RemoteOn(0x40080, mw3v.RemoteMask, mw3v.RemoteValue) && !Logic.RemoteOn(0x80, mw3v.RemoteMask, mw3v.RemoteValue) && !Logic.RemoteOn(double.NaN, mw3v.RemoteMask, mw3v.RemoteValue)
                && !Logic.RemoteOn(0xa0, mw3v.RemoteMask, mw3v.RemoteValue)
                && Logic.RemoteOn(0x20, -1, 0x20) && !Logic.RemoteOn(0x21, -1, 0x20)
                && Convert.ToString(c.Feels["sniper_fixed"][0][0]) == "OFF" && Convert.ToString(c.Feels["sniper_fixed"][1][0]) == "WEAPON");
            check("Modern Warfare 3: bare hands in a scripted scene are slack; the AC-130, mortar and ground turret keep their gun feel",
                mw3v != null && mw3v.HandsMask != 0 && Logic.RemoteOn(0xa0, mw3v.HandsMask, mw3v.HandsValue) && Logic.RemoteOn(0x80, mw3v.HandsMask, mw3v.HandsValue)
                && !Logic.RemoteOn(0x40000, mw3v.HandsMask, mw3v.HandsValue) && !Logic.RemoteOn(0x40080, mw3v.HandsMask, mw3v.HandsValue)
                && !Logic.RemoteOn(0x400a0, mw3v.HandsMask, mw3v.HandsValue) && Logic.RemoteOn(0x800, mw3v.HandsMask, mw3v.HandsValue) && Logic.RemoteOn(0, mw3v.HandsMask, mw3v.HandsValue)
                && !Logic.RemoteOn(double.NaN, mw3v.HandsMask, mw3v.HandsValue)
                && Logic.StateName(true, Logic.Kind("none", null), false, -1) == "none");
            check("Modern Warfare 3: any mounted gun counts by the weapon flags' gun bit, with no weapon in hand; bare hands and the bike do not",
                mw3v != null && Logic.GunInUse(0x40080, mw3v.GunMask, 0) && Logic.GunInUse(0x40000, mw3v.GunMask, 0) && !Logic.GunInUse(0x40080, mw3v.GunMask, 15)
                && !Logic.GunInUse(0xa0, mw3v.GunMask, 0) && !Logic.GunInUse(0x80, mw3v.GunMask, 0) && !Logic.GunInUse(0, mw3v.GunMask, 0)
                && !Logic.GunInUse(double.NaN, mw3v.GunMask, 0) && !Logic.GunInUse(0x40080, 0, 0));
            var awp = profiles.Find(p => p.Id == "aw");
            check("Advanced Warfare: the fire type is the standard numbering (0 automatic, 1 semi, 3 burst)",
                awp != null && awp.Fields["fire_type"].Chain.Length == 2 && awp.Fields["fire_type"].Chain[1] == 0x544
                && awp.FireMap[0] == "auto" && awp.FireMap[1] == "semi" && awp.FireMap[3] == "burst");
            check("Advanced Warfare: the cargo ship's railgun has the cannon feel",
                awp != null && awp.RemoteFeel == "cannon" && awp.RemoteValue == 0x20 && awp.RemoteWeapon == "cargo_ship_missile_railgun" && awp.Fields.ContainsKey("remote_state"));
            check("Advanced Warfare: the jet has the machine gun on L2 and missiles on R2",
                awp != null && awp.VehicleLevelFeels.Count == 1 && awp.VehicleLevelFeels[0].Key == "sidewinder_atlas_jet" && awp.VehicleLevelFeels[0].Value == "rockets_mg"
                && Convert.ToString(c.Feels["rockets_mg"][0][0]) == "VIBRATION" && Convert.ToString(c.Feels["rockets_mg"][1][0]) == "FEEDBACK");
            check("Advanced Warfare: the vehicle flag is ignored with a weapon in hand (the mech suit); Black Ops keeps its own rule",
                awp != null && awp.VehicleWithoutWeapon && bo1p != null && !bo1p.VehicleWithoutWeapon
                && Logic.Driving(16, false, true, 0) && !Logic.Driving(16, false, true, 30) && Logic.Driving(1, false, false, 30) && !Logic.Driving(0, false, true, 0));
            var vb = awp == null ? null : awp.Buttons;
            bool vbOk = vb != null && vb.Feels["X"] == "auto" && vb.Feels["Y"] == "cannon" && vb.Feels["B"] == "semi";
            if (vbOk)
            {
                long ms = 0; double ck = 1;
                Func<bool, bool, ushort, string> step = (inside, runs, btn) => { string r = null; for (int i = 0; i < 25; i++) { ms += 20; if (runs) ck++; r = vb.Update(inside, ck, true, btn, ms); } return r; };
                vbOk = step(false, true, 0) == null && step(true, true, 0) == "auto" && step(true, true, 0x8000) == "cannon" && step(true, true, 0) == "cannon"
                    && step(true, true, 0x2000) == "semi" && step(true, true, 0x4000) == "auto" && step(true, true, 0) == "auto"
                    // paused: B in the menu, still held as the game resumes, changes nothing
                    && step(true, false, 0) == "auto" && step(true, false, 0x2000) == "auto" && step(true, true, 0x2000) == "auto"
                    && step(true, true, 0) == "auto" && step(true, true, 0x8000) == "cannon" && step(false, true, 0) == null && step(true, true, 0) == "auto";
            }
            check("Advanced Warfare: the hover tank's weapon follows X, Y and B; presses in the pause menu are ignored", vbOk);
            var wawt = profiles.Find(p => p.Id == "waw");
            check("World at War: a tank gets the cannon feel, any other mounted gun the MG feel",
                wawt != null && wawt.Fields.ContainsKey("vehicle_type") && wawt.Fields["on_turret"].HasNone && wawt.Fields["on_turret"].NoneValue == 1023 && Logic.MountedKind(wawt.VehicleMap, 1) == "cannon"
                && Logic.MountedKind(wawt.VehicleMap, 4) == "mg" && Logic.MountedKind(wawt.VehicleMap, double.NaN) == "mg"
                && Logic.StateName(true, Logic.Kind("cannon", "auto"), false, -1) == "cannon");
            var mw2p = profiles.Find(p => p.Id == "mw2cr");
            string t8;
            check("MW2 Campaign Remastered: class 8 is a turret (MG feel, magazine ignored)",
                mw2p != null && mw2p.ClassMap.TryGetValue(8, out t8) && t8 == "turret");
            {
                // the module list used for the community-client check reads this very process (read rights only)
                IntPtr me = Native.OpenProcess(Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_READ, false, Process.GetCurrentProcess().Id);
                List<string> mine = me == IntPtr.Zero ? null : Native.ModuleNames(me);
                if (me != IntPtr.Zero) Native.CloseHandle(me);
                check("module list: every loaded module is listed (kernel32.dll among them)",
                    mine != null && mine.Exists(n => n.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase)));
            }
            // controller bridge (nothing is sent: Keys.Enabled is off for these checks)
            Keys.Enabled = false;
            try
            {
                var mw3 = profiles.Find(p => p.Id == "mw3");
                var mwr = profiles.Find(p => p.Id == "mwr");
                var waw = profiles.Find(p => p.Id == "waw");
                check("only World at War and Black Ops (menu cursor) have a controller bridge (Modern Warfare 3 uses MW3GamepadFix, Modern Warfare Remastered plays natively)", mw3 != null && mw3.Bridge == null && mw3.Fields.ContainsKey("in_menu") && mwr != null && mwr.Bridge == null && mwr.Fields.ContainsKey("in_menu") && waw != null && waw.Bridge != null && profiles.TrueForAll(p => p.Id == "waw" || p.Id == "bo1" || p.Bridge == null));
                bool rejected = false;
                try { BridgeLayout.FromJson(new JavaScriptSerializer().Deserialize<Dictionary<string, object>>("{\"buttons\":{\"A\":\"LAUNCH_NUKE\"}}"), "test"); }
                catch (Exception) { rejected = true; }
                check("a bridge layout naming an unknown key is refused", rejected);
                if (waw != null && waw.Bridge != null)
                {
                    var l = waw.Bridge;
                    var b = new Bridge();
                    var s = new XInputState();
                    int ai = Array.IndexOf(BridgeLayout.ButtonNames, "A");
                    s.Buttons = BridgeLayout.ButtonBits[ai]; s.RightTrigger = 255; s.LY = 32767;
                    b.Apply(l, s, 0.004, 0);
                    bool silent = b.HeldCount == 0;
                    s.Buttons = 0; s.RightTrigger = 0; s.LY = 0;
                    b.Apply(l, s, 0.004, 10);
                    b.Menu = true;
                    b.Apply(l, s, 0.004, 20);
                    s.Buttons = BridgeLayout.ButtonBits[ai];
                    b.Apply(l, s, 0.004, 30);
                    check("World at War: the bridge is menu-only (silent in play, Cross holds Enter in a menu)", l.MenuOnly && silent && b.IsHeld("ENTER"));
                    b.ResetForTest();
                }
                {
                    // no profile has a full layout since Modern Warfare 3's went (18 Dec 2026); the bridge still supports one
                    var l = BridgeLayout.FromJson(new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                        "{\"buttons\":{\"A\":\"SPACE\",\"B\":\"C\"},\"hold\":{\"B\":\"CTRL\"},\"hold_ms\":300,\"r2\":\"MOUSE1\",\"l2\":\"MOUSE2\",\"left_stick\":{\"up\":\"W\",\"down\":\"S\",\"left\":\"A\",\"right\":\"D\"}}"), "test");
                    var b = new Bridge();
                    var s = new XInputState();
                    s.RightTrigger = 200; s.LY = 30000;
                    b.Apply(l, s, 0.004, 0);
                    check("bridge: R2 pulled holds fire, stick up holds forward", b.IsHeld(l.R2) && b.IsHeld(l.Up));
                    s.RightTrigger = 0; s.LY = 0;
                    b.Apply(l, s, 0.004, 10);
                    check("bridge: letting go releases them", b.HeldCount == 0);
                    int bi = Array.IndexOf(BridgeLayout.ButtonNames, "B");
                    s.Buttons = BridgeLayout.ButtonBits[bi];
                    b.Apply(l, s, 0.004, 20);
                    b.Apply(l, s, 0.004, 20 + l.HoldMs + 5);
                    check("bridge: Circle held past hold_ms holds its hold action", l.Hold[bi] != null && b.IsHeld(l.Hold[bi]));
                    s.Buttons = 0;
                    b.Apply(l, s, 0.004, 20 + l.HoldMs + 50);
                    check("bridge: releasing Circle lets the hold action go", b.HeldCount == 0);
                    b.ResetForTest();
                }
                if (mwr != null && mwr.Bridge != null)
                {
                    var l = mwr.Bridge;
                    var b = new Bridge();
                    var s = new XInputState();
                    int ai = Array.IndexOf(BridgeLayout.ButtonNames, "A");
                    check("Modern Warfare Remastered: an in_menu value and menu buttons", mwr.Fields.ContainsKey("in_menu") && l.MenuTap != null && l.MenuTap[ai] == "ENTER");
                    b.Menu = true;
                    b.Apply(l, s, 0.004, 0);
                    s.Buttons = BridgeLayout.ButtonBits[ai];
                    s.LY = 32767;
                    b.Apply(l, s, 0.004, 10);
                    check("bridge in a menu: Cross holds Enter, the left stick moves nothing", b.IsHeld("ENTER") && !b.IsHeld(l.Tap[ai]) && !b.IsHeld(l.Up));
                    b.Menu = false;
                    b.Apply(l, s, 0.004, 20);
                    check("bridge leaving a menu: Enter let go, a Cross still held does not jump", !b.IsHeld("ENTER") && !b.IsHeld(l.Tap[ai]));
                    b.ResetForTest();
                    int bi2 = Array.IndexOf(BridgeLayout.ButtonNames, "B");
                    b.Menu = false; b.SoftMenu = true;
                    s = new XInputState();
                    b.Apply(l, s, 0.004, 100);
                    s.Buttons = BridgeLayout.ButtonBits[ai]; s.LY = 32767;
                    b.Apply(l, s, 0.004, 110);
                    check("bridge with no weapon in hand: movement still works, Cross sends its key and Enter", b.IsHeld(l.Up) && b.IsHeld(l.Tap[ai]) && b.IsHeld("ENTER"));
                    s.Buttons = 0; s.LY = 0; b.Apply(l, s, 0.004, 115);
                    s.Buttons = BridgeLayout.ButtonBits[bi2];
                    b.Apply(l, s, 0.004, 120);
                    check("bridge with no weapon in hand: Circle never sends Escape", !b.IsHeld("ESCAPE"));
                    b.ResetForTest();
                    b.Menu = true; b.SoftMenu = false;
                    s.Buttons = 0; b.Apply(l, s, 0.004, 120);
                    s.Buttons = BridgeLayout.ButtonBits[bi2]; b.Apply(l, s, 0.004, 130);
                    check("bridge in a real menu: Circle holds Escape", b.IsHeld("ESCAPE"));
                    b.ResetForTest();
                }
            }
            finally { Keys.Enabled = true; }
            Console.WriteLine(pass + " pass, " + fail + " fail");
            return fail == 0 ? 0 : 1;
        }
    }
}
