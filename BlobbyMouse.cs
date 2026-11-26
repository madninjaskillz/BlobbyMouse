// BlobbyMouse: a glass pointer overlay. Draws a click-through overlay pointer at the real cursor position while a
// Parsec session is active, so the pointer shows up in the Parsec video stream.
// Installed (signed, uiAccess so it can draw above shell pop-ups) at C:\Program Files\BlobbyMouse\;
// settings and log live in %LOCALAPPDATA%\BlobbyMouse. build.ps1 builds, signs and installs.
// Effects (see BlobbyMouse.ini, reloaded live): the pointer body bends like
// jelly when it moves (tip stays exactly on the hotspot), and liquid drips form, fall and splat.
//   BlobbyMouse.exe            run (single instance), draw only while a Parsec guest is connected
//   BlobbyMouse.exe --always   draw regardless of the Parsec detector (testing)
//   BlobbyMouse.exe --exit     close the running instance
// Build: .\build.ps1 (see README.md)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

class BlobbyMouse : Native
{
    public const string ClassName = "BlobbyMouseOverlay", DripClass = "BlobbyMouseDrip";
    // user-writable home for settings/log (the exe itself lives in Program Files)
    public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlobbyMouse");
    static IntPtr timer;
    static bool always, active;
    static Layer cursorLayer;
    static readonly List<Layer> dripLayers = new List<Layer>();
    static readonly SessionDetector detector = new SessionDetector();
    static readonly Config cfg = new Config();
    static readonly Random rnd = new Random();
    static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    static int lastDetect = int.MinValue / 2, lastTopmost, periodMs;
    static double lastT, lastMoveT = -100, spawnAcc, lastFxT;

    // sprite = the current cursor shape (premultiplied BGRA) and derived geometry
    static IntPtr spriteCursor = new IntPtr(-1);
    static uint spriteDpi;
    static int[] spr, frame;
    static int sw, sh, hx, hy, margin, bx0, bx1, by0, by1; // bx/by: opaque bounding box of the sprite
    static float scale = 1, L = 32, maxBend;
    static readonly List<PointF> anchors = new List<PointF>();
    static readonly List<float> anchorWeights = new List<float>();

    // glass: per inside-pixel lookup tables built once per shape (see BuildGlass)
    static MagCapture mag;
    static int[] src, glassImg, cap, gIdx, gOff, gMul, gAdd, gCov;
    static float[] gBend;
    static int maxOff, capW, capH, capX, capY, capSeq = -1;
    static bool glassOn;

    // motion state
    static POINT lastPt; static bool havePt, deformedOnScreen;
    static float velX, velY, bendX, bendY, bendVX, bendVY;
    static int lastWinX = int.MinValue, lastWinY;

    class Hanging { public PointF A; public float R, P; }
    class Falling { public float X, Y, VX, VY, R, Fallen, FallDist, SplatT = -1; public int ShapeKey = -1; public Layer Layer, DrawnLayer; }
    static readonly List<Hanging> hanging = new List<Hanging>();
    static readonly List<Falling> falling = new List<Falling>();

    [STAThread]
    static int Main(string[] args)
    {
        foreach (var a in args)
        {
            if (a == "--always") always = true;
            else if (a == "--restore") { SysCursors.Restore(); return 0; }   // recovery: bring the Windows pointer back
            else if (a == "--watchdog") { Watchdog(args); return 0; }
            else if (a == "--exit")
            {
                IntPtr w = FindWindow(ClassName, null);
                if (w != IntPtr.Zero) PostMessage(w, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
                return 0;
            }
        }
        bool created;
        var mutex = new Mutex(true, @"Local\BlobbyMouse.SingleInstance", out created);
        if (!created) return 0;
        SysCursors.Restore();   // recover real pointers if a previous run died while they were hidden
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { SysCursors.Restore(); Log("crash: " + e.ExceptionObject); };

        SetProcessDpiAwarenessContext(new IntPtr(-4)); // per-monitor v2: physical pixels everywhere
        RegisterClasses();
        try { Directory.CreateDirectory(DataDir); } catch { }
        cfg.Load(Path.Combine(DataDir, "BlobbyMouse.ini"));
        cursorLayer = new Layer(ClassName);
        if (cursorLayer.Hwnd == IntPtr.Zero) return 1;
        toastLayer = new Layer(DripClass);
        mag = new MagCapture();
        UpdateExclusions();
        RegisterToggleHotkey();

        timer = CreateWaitableTimerExW(IntPtr.Zero, null, 2 /*HIGH_RESOLUTION*/, 0x1F0003);
        if (timer == IntPtr.Zero) timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, 0x1F0003);
        SetPeriod(250);

        var handles = new[] { timer };
        MSG msg;
        try
        {
            while (true)
            {
                uint r = MsgWaitForMultipleObjects(1, handles, false, 0xFFFFFFFF, 0x04FF /*QS_ALLINPUT*/);
                if (r == 0)
                {
                    try { Tick(); }
                    catch (Exception e) { HideAll(); SysCursors.Restore(); Log("tick error: " + e.Message); }
                }
                while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
                {
                    if (msg.message == 0x0012 /*WM_QUIT*/) { GC.KeepAlive(mutex); return 0; }
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
        }
        finally { SysCursors.Restore(); }
    }

    static void SetPeriod(int ms)
    {
        if (ms == periodMs) return;
        periodMs = ms;
        long due = -10000L * ms;
        SetWaitableTimer(timer, ref due, ms, IntPtr.Zero, IntPtr.Zero, false);
    }

    static void Tick()
    {
        int now = Environment.TickCount;
        double t = clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(Math.Max(t - lastT, 0.001), 0.05);
        lastT = t;
        if (now - lastDetect >= 1000)
        {
            lastDetect = now;
            parsecActive = detector.IsActive();
            active = always || manualOn || parsecActive;
            if (cfg.ReloadIfChanged()) { spriteCursor = new IntPtr(-1); RegisterToggleHotkey(); }
        }
        UpdateToast(t);
        SetPeriod(active || toastLayer.Shown ? 8 : 250);
        if ((manualOn || SysCursors.Hidden || cfg.HideSystemCursorInParsec) && now - lastDesktopCheck >= 100)
        {
            lastDesktopCheck = now;
            onDefaultDesktop = InputDesktopIsDefault();   // UAC / Ctrl+Alt+Del / lock screen -> not Default
        }
        else if (!manualOn && !SysCursors.Hidden && !cfg.HideSystemCursorInParsec) onDefaultDesktop = true;
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
        if (!active || !onDefaultDesktop || !GetCursorInfo(ref ci) || (ci.flags & 1) == 0 || ci.hCursor == IntPtr.Zero)
        {
            if (SysCursors.Hidden) Log("overlay can't draw (active=" + active + " desktop=" + onDefaultDesktop + " flags=" + ci.flags + "): restoring system pointers");
            HideAll(); UpdateSystemCursor(t, false); return;
        }

        uint dpi, dpiY;
        if (GetDpiForMonitor(MonitorFromPoint(ci.pt, 2), 0, out dpi, out dpiY) != 0) dpi = 96;
        bool reshaped = false;
        if (ci.hCursor != spriteCursor || dpi != spriteDpi) { LoadSprite(ci.hCursor, dpi); reshaped = true; }

        // smoothed cursor velocity (physical px/s)
        if (havePt)
        {
            float k = 1 - (float)Math.Exp(-dt / 0.03);
            velX += ((ci.pt.X - lastPt.X) / dt - velX) * k;
            velY += ((ci.pt.Y - lastPt.Y) / dt - velY) * k;
        }
        lastPt = ci.pt; havePt = true;
        float speed = (float)Math.Sqrt(velX * velX + velY * velY);
        if (speed > 40 * scale) lastMoveT = t;

        // jelly bend: under-damped spring chasing a lag vector opposite to the motion
        if (cfg.Bend && maxBend > 0)
        {
            float tx = 0, ty = 0;
            if (speed > 1)
            {
                float mag = maxBend * (float)Math.Tanh(speed * 0.012f * cfg.BendStrength / maxBend);
                tx = -velX / speed * mag; ty = -velY / speed * mag;
            }
            const float K = 220, D = 10.5f;
            bendVX += (K * (tx - bendX) - D * bendVX) * dt; bendVY += (K * (ty - bendY) - D * bendVY) * dt;
            bendX += bendVX * dt; bendY += bendVY * dt;
            float m = (float)Math.Sqrt(bendX * bendX + bendY * bendY), lim = maxBend * 1.25f;
            if (m > lim) { bendX *= lim / m; bendY *= lim / m; }
            if (m < 0.2f && Math.Abs(bendVX) + Math.Abs(bendVY) < 3 && speed < 5) bendX = bendY = bendVX = bendVY = 0;
        }
        else bendX = bendY = bendVX = bendVY = 0;

        UpdateDrips(t, dt, speed);

        int wx = ci.pt.X - hx - margin, wy = ci.pt.Y - hy - margin;
        bool deformed = bendX != 0 || bendY != 0 || hanging.Count > 0;
        // the pointer position follows every tick (~125 Hz); effect frames are redrawn at <= ~60 Hz,
        // and the glass keeps refreshing what is underneath at ~12 Hz while the pointer is still
        bool moving = t - lastMoveT < 0.2;
        double interval = glassOn && !moving && !deformed ? 1 / 12.0 : 0.0155;
        bool fxFrame = t - lastFxT >= interval || reshaped;
        if (fxFrame && (glassOn || deformed || deformedOnScreen || reshaped))
        {
            lastFxT = t;
            RenderCursor(wx, wy);
            cursorLayer.Commit(wx, wy, 255);
            deformedOnScreen = deformed || glassOn;
        }
        else if (deformedOnScreen) cursorLayer.Commit(wx, wy, 255, false);
        else if (wx != lastWinX || wy != lastWinY || !cursorLayer.Shown) cursorLayer.Move(wx, wy);
        lastWinX = wx; lastWinY = wy;

        if (fxFrame && falling.Count > 0) { lastFxT = t; foreach (var f in falling) DrawFalling(f); }
        if (now - lastTopmost > 500)
        {
            lastTopmost = now;
            cursorLayer.Move(wx, wy);
            foreach (var f in falling) f.Layer.Move(f.Layer.X, f.Layer.Y);
        }
        UpdateSystemCursor(t, cursorLayer.Shown);
    }

    // ---- manual mode: hotkey, hiding the real Windows pointer, safety -------------------
    static bool manualOn, parsecActive, onDefaultDesktop = true;
    static int lastDesktopCheck;
    static double overlayOkSince = -1, toastStart = -10;
    static Layer toastLayer;
    static string toastText;
    static Point toastPos;

    // Hide the system pointers only while our overlay is really drawing; otherwise keep them real.
    static void UpdateSystemCursor(double t, bool overlayOk)
    {
        bool want = (manualOn || (cfg.HideSystemCursorInParsec && parsecActive)) && overlayOk && onDefaultDesktop;
        if (!want)
        {
            overlayOkSince = -1;
            if (SysCursors.Hidden) { SysCursors.Restore(); spriteCursor = new IntPtr(-1); }
            return;
        }
        if (SysCursors.Hidden) return;
        if (overlayOkSince < 0) overlayOkSince = t;
        if (t - overlayOkSince < 0.3) return;                      // must have been drawing for a moment first
        StartWatchdog();
        SysCursors.Hide();
        spriteCursor = new IntPtr(-1);                            // redraw from the cached real shapes
    }

    static void Toggle()
    {
        manualOn = !manualOn;
        Log("hotkey: manual " + (manualOn ? "ON" : "OFF"));
        lastDetect = int.MinValue / 2;                            // re-evaluate on the next tick
        if (!manualOn && SysCursors.Hidden) { SysCursors.Restore(); spriteCursor = new IntPtr(-1); }
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf(typeof(CURSORINFO)) };
        GetCursorInfo(ref ci);
        toastText = manualOn ? "Glass pointer on" : "Glass pointer off";
        toastPos = new Point(ci.pt.X, ci.pt.Y);
        toastStart = clock.Elapsed.TotalSeconds;
        DrawToast();
        SetPeriod(8);
    }

    static void DrawToast()
    {
        uint dpi, dy;
        if (GetDpiForMonitor(MonitorFromPoint(new POINT { X = toastPos.X, Y = toastPos.Y }, 2), 0, out dpi, out dy) != 0) dpi = 96;
        float k = dpi / 96f;
        using (var font = new Font("Segoe UI", 10 * k, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            int w, h;
            using (var tmp = new Bitmap(1, 1)) using (var g0 = Graphics.FromImage(tmp))
            {
                var sz = g0.MeasureString(toastText, font);
                w = (int)(sz.Width + 20 * k); h = (int)(sz.Height + 10 * k);
            }
            toastLayer.Ensure(w, h);
            var g = toastLayer.G;
            g.Clear(Color.Transparent);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var path = new GraphicsPath())
            {
                float r = h / 2f;
                path.AddArc(0, 0, 2 * r, h - 1, 90, 180); path.AddArc(w - 1 - 2 * r, 0, 2 * r, h - 1, 270, 180); path.CloseFigure();
                using (var b = new SolidBrush(Color.FromArgb(200, 20, 22, 28))) g.FillPath(b, path);
                using (var p = new Pen(Color.FromArgb(90, 255, 255, 255), 1)) g.DrawPath(p, path);
            }
            using (var b = new SolidBrush(Color.FromArgb(235, 255, 255, 255))) g.DrawString(toastText, font, b, 10 * k, 5 * k);
            g.Flush();
            toastPos = new Point(toastPos.X + (int)(28 * k), toastPos.Y + (int)(36 * k));
        }
    }

    static void UpdateToast(double t)
    {
        double age = t - toastStart;
        if (age > 1.4) { toastLayer.Hide(); return; }
        double a = age < 0.15 ? age / 0.15 : age > 1.0 ? (1.4 - age) / 0.4 : 1;
        toastLayer.Commit(toastPos.X, toastPos.Y, (byte)(255 * Math.Max(0, Math.Min(1, a))));
    }

    static int hotkeyMods, hotkeyVk;
    static void RegisterToggleHotkey()
    {
        int mods, vk;
        if (!ParseHotkey(cfg.Hotkey, out mods, out vk)) { Log("hotkey: cannot parse '" + cfg.Hotkey + "'"); return; }
        if (mods == hotkeyMods && vk == hotkeyVk) return;
        if (hotkeyVk != 0) UnregisterHotKey(cursorLayer.Hwnd, 1);
        hotkeyMods = mods; hotkeyVk = vk;
        if (RegisterHotKey(cursorLayer.Hwnd, 1, (uint)(mods | 0x4000 /*NOREPEAT*/), (uint)vk)) { Log("hotkey: registered " + cfg.Hotkey); UseHook(false); }
        else
        {
            // Another app already owns this combination: catch it with a low-level keyboard hook
            // instead (it sees keys before hotkeys are dispatched) and swallow it so only we react.
            Log("hotkey: " + cfg.Hotkey + " is registered by another app (error " + Marshal.GetLastWin32Error() + "); using a keyboard hook instead");
            UseHook(true);
        }
    }

    static IntPtr kbHook;
    static HookProc kbHookRef = KeyboardHook;
    static bool swallowedDown;
    static void UseHook(bool on)
    {
        if (on && kbHook == IntPtr.Zero) kbHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, kbHookRef, GetModuleHandle(null), 0);
        else if (!on && kbHook != IntPtr.Zero) { UnhookWindowsHookEx(kbHook); kbHook = IntPtr.Zero; }
        if (on && kbHook == IntPtr.Zero) Log("hotkey: keyboard hook FAILED too");
    }

    static IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int vk = Marshal.ReadInt32(lParam), msg = wParam.ToInt32();
            if (vk == hotkeyVk)
            {
                bool down = msg == 0x100 || msg == 0x104;
                if (down)
                {
                    int mods = (Pressed(0x11) ? 2 : 0) | (Pressed(0x12) ? 1 : 0) | (Pressed(0x10) ? 4 : 0) | (Pressed(0x5B) || Pressed(0x5C) ? 8 : 0);
                    if (mods == hotkeyMods)
                    {
                        if (!swallowedDown) PostMessage(cursorLayer.Hwnd, 0x0312, new IntPtr(1), IntPtr.Zero);
                        swallowedDown = true;
                        return new IntPtr(1);
                    }
                }
                else if (swallowedDown) { swallowedDown = false; return new IntPtr(1); }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    static bool Pressed(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    static bool ParseHotkey(string s, out int mods, out int vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in s.Split('+'))
        {
            string p = raw.Trim().ToUpperInvariant();
            if (p == "CTRL" || p == "CONTROL") mods |= 2;
            else if (p == "ALT") mods |= 1;
            else if (p == "SHIFT") mods |= 4;
            else if (p == "WIN") mods |= 8;
            else if (p.Length == 1 && char.IsLetterOrDigit(p[0])) vk = p[0];
            else if (p.Length >= 2 && p[0] == 'F' && int.TryParse(p.Substring(1), out vk) && vk >= 1 && vk <= 24) vk = 0x6F + vk;
            else return false;
        }
        return vk != 0;
    }

    static bool InputDesktopIsDefault()
    {
        IntPtr d = OpenInputDesktop(0, false, 0x0001 /*DESKTOP_READOBJECTS*/);
        if (d == IntPtr.Zero) return false;                          // secure desktop: no access
        try
        {
            var buf = new byte[256]; uint need;
            if (!GetUserObjectInformation(d, 2 /*UOI_NAME*/, buf, (uint)buf.Length, out need)) return false;
            return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(need, (uint)buf.Length)).TrimEnd('\0').Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(d); }
    }

    // A tiny helper process that restores the Windows pointers if we die without cleaning up (e.g. killed).
    static System.Diagnostics.Process watchdog;
    static void StartWatchdog()
    {
        try
        {
            if (watchdog != null && !watchdog.HasExited) return;
            // The helper is the small non-uiAccess launcher in %LOCALAPPDATA% (a uiAccess exe can't be
            // CreateProcess'd directly); fall back to ShellExecute of ourselves if it is missing.
            string stub = Path.Combine(DataDir, "BlobbyMouse.exe"), self = System.Reflection.Assembly.GetExecutingAssembly().Location;
            bool useStub = File.Exists(stub) && !string.Equals(Path.GetFullPath(stub), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase);
            var psi = new System.Diagnostics.ProcessStartInfo(useStub ? stub : self,
                "--watchdog " + System.Diagnostics.Process.GetCurrentProcess().Id) { UseShellExecute = !useStub, CreateNoWindow = true };
            watchdog = System.Diagnostics.Process.Start(psi);
            if (watchdog == null) Log("watchdog: no process handle");
        }
        catch (Exception e) { Log("watchdog: " + e.Message); }
    }

    static void Watchdog(string[] args)
    {
        int pid;
        if (args.Length < 2 || !int.TryParse(args[Array.IndexOf(args, "--watchdog") + 1], out pid)) return;
        try { System.Diagnostics.Process.GetProcessById(pid).WaitForExit(); } catch { }
        SysCursors.Restore();
    }

    public static void Log(string line)
    {
        try
        {
            string p = Path.Combine(DataDir, "BlobbyMouse.log");
            if (File.Exists(p) && new FileInfo(p).Length > 256 * 1024) File.Delete(p);
            File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line + Environment.NewLine);
        }
        catch { }
    }

    static void HideAll()
    {
        if (mag != null && cursorLayer.Shown) mag.Stop();
        cursorLayer.Hide();
        foreach (var f in falling) f.Layer.Hide();
        falling.Clear(); hanging.Clear();
        havePt = false; lastFxT = -1; velX = velY = bendX = bendY = bendVX = bendVY = 0; deformedOnScreen = true;
    }

    // ---- sprite ---------------------------------------------------------------------------
    static void LoadSprite(IntPtr hCursor, uint dpi)
    {
        spriteCursor = hCursor; spriteDpi = dpi; scale = dpi / 96f;
        int w, h, x, y;
        IntPtr real;   // while the system pointers are blanked, draw from copies of the real ones
        int[] px = CursorPixels(SysCursors.Hidden && SysCursors.Cache.TryGetValue(hCursor, out real) ? real : hCursor, out w, out h, out x, out y);
        if (px == null) px = ArrowPixels(dpi, out w, out h, out x, out y);
        else
        {
            // Some cursors come back at 96-DPI size; scale them up to the monitor's cursor size.
            int want = GetSystemMetricsForDpi(13 /*SM_CXCURSOR*/, dpi), f = want > 0 ? (int)Math.Round((double)want / w) : 1;
            if (f >= 2) { px = Scale(px, w, h, f); w *= f; h *= f; x *= f; y *= f; }
        }
        if (Math.Abs(cfg.PointerScale - 1) > 0.01f) px = ScaleSmooth(px, ref w, ref h, ref x, ref y, cfg.PointerScale);
        spr = src = px; sw = w; sh = h; hx = x; hy = y;
        // characteristic length = farthest opaque pixel from the hotspot; drips hang off the lowest edges
        L = 1; anchors.Clear(); anchorWeights.Clear();
        bx0 = w; bx1 = 0; by0 = h; by1 = 0;
        for (int cy = 0; cy < h; cy++) for (int cx = 0; cx < w; cx++)
            if (px[cy * w + cx] != 0) { bx0 = Math.Min(bx0, cx); bx1 = Math.Max(bx1, cx + 1); by0 = Math.Min(by0, cy); by1 = Math.Max(by1, cy + 1); }
        for (int cx = 0; cx < w; cx++)
        {
            int bottom = -1;
            for (int cy = 0; cy < h; cy++)
                if (((uint)px[cy * w + cx] >> 24) > 140)
                {
                    bottom = cy;
                    L = Math.Max(L, (float)Math.Sqrt((cx - x) * (cx - x) + (cy - y) * (cy - y)));
                }
            if (bottom < 0) continue;
            anchors.Add(new PointF(cx + 0.5f, bottom + 0.5f - 1.2f * scale));
            anchorWeights.Add((float)Math.Pow(Math.Max(0.05, (bottom - y + 1.0) / h), 6));
        }
        maxBend = 0.6f * L * Math.Min(cfg.BendStrength, 2f);
        margin = (int)Math.Ceiling((cfg.Bend ? maxBend * 1.3f : 0) + (cfg.Drips ? 8 * DripRadius() : 0)) + 2
                 + (cfg.Shadow ? ShadowOff() + 2 * ShadowRad() + 2 : 0);
        frame = new int[(sw + 2 * margin) * (sh + 2 * margin)];
        cursorLayer.Ensure(sw + 2 * margin, sh + 2 * margin);
        hanging.Clear();
        deformedOnScreen = true;
        glassOn = cfg.Glass && mag.Ok;
        if (glassOn) BuildGlass();
    }

    // Bilinear resize of a premultiplied sprite; the hotspot pixel maps exactly (dst = src * k).
    static int[] ScaleSmooth(int[] px, ref int w, ref int h, ref int x, ref int y, float k)
    {
        int nw = Math.Max(1, (int)Math.Round(w * k)), nh = Math.Max(1, (int)Math.Round(h * k));
        var o = new int[nw * nh];
        int ow = w, oh = h;
        for (int j = 0; j < nh; j++) for (int i = 0; i < nw; i++)
        {
            float sx = Math.Max(0, (i + 0.5f) / k - 0.5f), sy = Math.Max(0, (j + 0.5f) / k - 0.5f);
            int x0 = Math.Min((int)sx, ow - 1), y0 = Math.Min((int)sy, oh - 1), x1 = Math.Min(x0 + 1, ow - 1), y1 = Math.Min(y0 + 1, oh - 1);
            float fx = sx - x0, fy = sy - y0;
            uint p00 = (uint)px[y0 * ow + x0], p10 = (uint)px[y0 * ow + x1], p01 = (uint)px[y1 * ow + x0], p11 = (uint)px[y1 * ow + x1];
            uint res = 0;
            for (int s = 0; s < 32; s += 8)
            {
                float c = ((p00 >> s) & 255) * (1 - fx) * (1 - fy) + ((p10 >> s) & 255) * fx * (1 - fy)
                        + ((p01 >> s) & 255) * (1 - fx) * fy + ((p11 >> s) & 255) * fx * fy;
                res |= (uint)Math.Min(255, (int)(c + 0.5f)) << s;
            }
            o[j * nw + i] = (int)res;
        }
        w = nw; h = nh; x = (int)Math.Round(x * k); y = (int)Math.Round(y * k);
        return o;
    }

    // Glass: treat the shape as a thick lens. A distance-to-edge field gives a rounded dome
    // (steep at the rim, flat in the middle); its slope sets how far each pixel looks sideways
    // into the background (refraction, slightly different per colour channel), and its normal
    // gives a top-left specular highlight and darker edges. A thin dark rim + light inner line
    // keep the outline readable on any background. Per frame this is just table lookups.
    static void BuildGlass()
    {
        int w = sw, h = sh, n = w * h;
        var d = new float[n];
        const float INF = 1e6f, D2 = 1.41421f;
        for (int i = 0; i < n; i++) d[i] = ((uint)spr[i] >> 24) >= 128 ? INF : 0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)       // chamfer distance, forward pass
        {
            int i = y * w + x; if (d[i] == 0) continue;
            float v = d[i];
            v = Math.Min(v, (x > 0 ? d[i - 1] : 0) + 1); v = Math.Min(v, (y > 0 ? d[i - w] : 0) + 1);
            v = Math.Min(v, (x > 0 && y > 0 ? d[i - w - 1] : 0) + D2); v = Math.Min(v, (x < w - 1 && y > 0 ? d[i - w + 1] : 0) + D2);
            d[i] = v;
        }
        for (int y = h - 1; y >= 0; y--) for (int x = w - 1; x >= 0; x--) // backward pass
        {
            int i = y * w + x; if (d[i] == 0) continue;
            float v = d[i];
            v = Math.Min(v, (x < w - 1 ? d[i + 1] : 0) + 1); v = Math.Min(v, (y < h - 1 ? d[i + w] : 0) + 1);
            v = Math.Min(v, (x < w - 1 && y < h - 1 ? d[i + w + 1] : 0) + D2); v = Math.Min(v, (x > 0 && y < h - 1 ? d[i + w - 1] : 0) + D2);
            d[i] = v;
        }
        float R = 1;
        for (int i = 0; i < n; i++) R = Math.Max(R, d[i]);
        R = Math.Min(R, 12 * scale * cfg.PointerScale);
        R = Math.Max(1.5f, R * cfg.GlassBevel);                       // bevel width: flat top beyond it
        var hgt = new float[n];
        for (int i = 0; i < n; i++)
        {
            float u = 1 - Math.Min(d[i] / R, 1);
            hgt[i] = d[i] > 0 ? R * (float)Math.Sqrt(1 - u * u) : 0;
        }
        var hs = new float[n];                                        // 3x3 blur for smooth normals
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            float s = 0; int c = 0;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int xx = x + dx, yy = y + dy;
                if (xx >= 0 && yy >= 0 && xx < w && yy < h) { s += hgt[yy * w + xx]; c++; }
            }
            hs[y * w + x] = s / c;
        }
        float k = 3.5f * scale * cfg.PointerScale / 2 * cfg.GlassStrength, rim = Math.Max(1f, 0.6f * scale * cfg.PointerScale);
        float lx = -0.5f, ly = -0.7f, lz = 1f, ll = (float)Math.Sqrt(lx * lx + ly * ly + lz * lz);
        float hx_ = lx / ll, hy_ = ly / ll, hz_ = lz / ll + 1, hl = (float)Math.Sqrt(hx_ * hx_ + hy_ * hy_ + hz_ * hz_);
        hx_ /= hl; hy_ /= hl; hz_ /= hl;
        Color tint = cfg.GlassTint; float ta = cfg.GlassTintAmount;
        var idx = new List<int>();
        for (int i = 0; i < n; i++) if (((uint)spr[i] >> 24) > 0) idx.Add(i);
        int m = idx.Count;
        gIdx = idx.ToArray(); gOff = new int[m * 6]; gMul = new int[m]; gAdd = new int[m * 3]; gCov = new int[m]; gBend = new float[m];
        maxOff = 1;
        for (int j = 0; j < m; j++)
        {
            int i = gIdx[j], x = i % w, y = i / w;
            float gx = ((x < w - 1 ? hs[i + 1] : 0) - (x > 0 ? hs[i - 1] : 0)) / 2;
            float gy = ((y < h - 1 ? hs[i + w] : 0) - (y > 0 ? hs[i - w] : 0)) / 2;
            float gm = (float)Math.Sqrt(gx * gx + gy * gy);
            if (gm > 3) { gx *= 3 / gm; gy *= 3 / gm; }
            for (int ch = 0; ch < 3; ch++)                            // R, G, B refract slightly differently
            {
                float disp = k * (1 + 0.12f * ch);
                int ox = (int)Math.Round(-gx * disp), oy = (int)Math.Round(-gy * disp);
                gOff[j * 6 + ch * 2] = ox; gOff[j * 6 + ch * 2 + 1] = oy;
                maxOff = Math.Max(maxOff, Math.Max(Math.Abs(ox), Math.Abs(oy)));
            }
            float nx = -gx, ny = -gy, nz = 1, nl = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            nx /= nl; ny /= nl; nz /= nl;
            float ndh = Math.Max(0, nx * hx_ + ny * hy_ + nz * hz_);
            float spec = 0.85f * (float)Math.Pow(ndh, 50) + 0.12f * (float)Math.Pow(ndh, 6);
            float mul = (1 - ta) * (1 - 0.35f * (1 - nz));            // darker towards the steep rim
            float ar = tint.R * ta + 255 * spec, ag = tint.G * ta + 255 * spec, ab = tint.B * ta + 255 * spec;
            float dd = d[i];
            float ol = cfg.GlassOutline;
            if (dd <= rim) { float f = 1 - 0.88f * ol; mul *= f; ar = ar * f + 8 * ol; ag = ag * f + 8 * ol; ab = ab * f + 12 * ol; }   // dark outline
            else if (dd <= rim * 2.2f) { float f = 1 - 0.45f * ol; mul *= f; ar = ar * f + 115 * ol; ag = ag * f + 115 * ol; ab = ab * f + 115 * ol; } // light inner line
            gMul[j] = (int)(mul * 256);
            gAdd[j * 3] = (int)ar; gAdd[j * 3 + 1] = (int)ag; gAdd[j * 3 + 2] = (int)ab;
            gCov[j] = (int)((uint)spr[i] >> 24);
            gBend[j] = Bendiness(x - hx, y - hy);
        }
        glassImg = new int[n];
        src = glassImg;
    }

    // Fill glassImg from the captured background (cap covers the window rect grown by maxOff).
    static int[] frostBuf, frostTmp; static bool frostOn;
    // Frosted glass: box-blur the captured background (2 passes per axis ~ gaussian) in place.
    static void Frost()
    {
        int rad = (int)Math.Round(cfg.GlassFrost * 2f * scale);
        if (rad < 1 || cap == null) return;
        int w = capW, h = capH, n = w * h;
        if (frostBuf == null || frostBuf.Length < n) { frostBuf = new int[n]; frostTmp = new int[n]; }
        Array.Copy(cap, frostBuf, n);
        for (int pass = 0; pass < 2; pass++)
        {
            BoxLine(frostBuf, frostTmp, w, h, rad, 1, w);   // horizontal
            BoxLine(frostTmp, frostBuf, h, w, rad, w, 1);   // vertical
        }
    }
    // Blur `len`-long lines (stride `step`), `lines` of them (spaced `lineStep`), src -> dst.
    static void BoxLine(int[] a, int[] o, int len, int lines, int rad, int step, int lineStep)
    {
        int win = rad * 2 + 1;
        for (int l = 0; l < lines; l++)
        {
            int b0 = l * lineStep, sr = 0, sg = 0, sb = 0;
            for (int k = -rad; k <= rad; k++)
            {
                int px = a[b0 + Math.Min(len - 1, Math.Max(0, k)) * step];
                sr += (px >> 16) & 255; sg += (px >> 8) & 255; sb += px & 255;
            }
            for (int i = 0; i < len; i++)
            {
                o[b0 + i * step] = ((sr / win) << 16) | ((sg / win) << 8) | (sb / win);
                int pa = a[b0 + Math.Min(len - 1, i + rad + 1) * step], pr = a[b0 + Math.Max(0, i - rad) * step];
                sr += ((pa >> 16) & 255) - ((pr >> 16) & 255); sg += ((pa >> 8) & 255) - ((pr >> 8) & 255); sb += (pa & 255) - (pr & 255);
            }
        }
    }

    static void ComposeGlass(int offX, int offY)
    {
        int w = sw, baseX = margin + offX, baseY = margin + offY;
        bool frosted = (int)Math.Round(cfg.GlassFrost * 2f * scale) >= 1;
        frostOn = frosted; if (frosted) Frost();
        for (int j = 0; j < gIdx.Length; j++)
        {
            int i = gIdx[j], x = i % w + baseX, y = i / w + baseY;
            if (bendX != 0 || bendY != 0) { float s = gBend[j]; x += (int)Math.Round(bendX * s); y += (int)Math.Round(bendY * s); }
            int o = j * 6, mul = gMul[j], cov = gCov[j];
            int r = (CapPx(x + gOff[o], y + gOff[o + 1]) >> 16) & 255;
            int g = (CapPx(x + gOff[o + 2], y + gOff[o + 3]) >> 8) & 255;
            int b = CapPx(x + gOff[o + 4], y + gOff[o + 5]) & 255;
            r = Math.Min(255, (r * mul >> 8) + gAdd[j * 3]); g = Math.Min(255, (g * mul >> 8) + gAdd[j * 3 + 1]); b = Math.Min(255, (b * mul >> 8) + gAdd[j * 3 + 2]);
            glassImg[i] = (cov << 24) | ((r * cov / 255) << 16) | ((g * cov / 255) << 8) | (b * cov / 255);
        }
    }

    // BLOBBYMOUSE_DUMP=<folder>: once a second save the captured background (for checking that
    // the overlay never appears in its own capture).
    static readonly string dumpDir = Environment.GetEnvironmentVariable("BLOBBYMOUSE_DUMP");
    static int dumpN, lastDump;
    static void DebugDump()
    {
        if (string.IsNullOrEmpty(dumpDir) || Environment.TickCount - lastDump < 1000) return;
        lastDump = Environment.TickCount;
        try
        {
            using (var b = new Bitmap(capW, capH, PixelFormat.Format32bppRgb))
            {
                var data = b.LockBits(new Rectangle(0, 0, capW, capH), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                Marshal.Copy(cap, 0, data.Scan0, capW * capH);
                b.UnlockBits(data);
                b.Save(Path.Combine(dumpDir, string.Format("cap_{0:D3}_{1}_{2}.png", dumpN++, capX, capY)));
            }
        }
        catch { }
    }

    static int CapPx(int x, int y)
    {
        x = x < 0 ? 0 : x >= capW ? capW - 1 : x; y = y < 0 ? 0 : y >= capH ? capH - 1 : y;
        return (frostOn && frostBuf != null && frostBuf.Length >= capW * capH ? frostBuf : cap)[y * capW + x];
    }

    static void UpdateExclusions()
    {
        if (!mag.Ok) return;
        var list = new List<IntPtr> { cursorLayer.Hwnd };
        foreach (var l in dripLayers) list.Add(l.Hwnd);
        if (toastLayer != null) list.Add(toastLayer.Hwnd);
        mag.Exclude(list.ToArray());
    }

    static float DripRadius() { return 4.2f * scale * cfg.DripSize; }

    // displacement factor: 0 at the hotspot (tip never moves), growing with distance squared
    static float Bendiness(float u, float v) { return Math.Min((u * u + v * v) / (L * L), 2.25f); }

    static void RenderCursor(int wx, int wy)
    {
        int W = sw + 2 * margin, H = sh + 2 * margin;
        src = spr;
        if (glassOn)
        {
            // background under the window (+ refraction reach, + a lead while moving), captured with
            // our own windows excluded on the capture thread; use the newest finished frame
            bool moving = lastT - lastMoveT < 0.2;
            int lead = (int)(48 * scale), pad = maxOff + lead;   // constant size: the capture window is only rebuilt when the shape changes
            mag.Request(wx - pad, wy - pad, W + 2 * pad, H + 2 * pad, moving ? 8 : 70);
            capSeq = mag.Latest(capSeq, ref cap, out capX, out capY, out capW, out capH);
            if (capSeq >= 0) { ComposeGlass(wx - capX, wy - capY); src = glassImg; DebugDump(); }
        }
        Array.Clear(frame, 0, frame.Length);
        if (bendX == 0 && bendY == 0)
            for (int y = 0; y < sh; y++) Array.Copy(src, y * sw, frame, (y + margin) * W + margin, sw);
        else
        {
            // only visit output pixels the displaced sprite can reach
            float smax = 0;
            foreach (var px in new[] { bx0, bx1 }) foreach (var py in new[] { by0, by1 }) smax = Math.Max(smax, Bendiness(px - hx, py - hy));
            float dx = bendX * smax, dy = bendY * smax;
            int x0 = Math.Max(0, (int)(bx0 + Math.Min(0, dx)) + margin - 2), x1 = Math.Min(W, (int)(bx1 + Math.Max(0, dx)) + margin + 3);
            int y0 = Math.Max(0, (int)(by0 + Math.Min(0, dy)) + margin - 2), y1 = Math.Min(H, (int)(by1 + Math.Max(0, dy)) + margin + 3);
            for (int oy = y0; oy < y1; oy++) for (int ox = x0; ox < x1; ox++)
            {
                // inverse map: src = out - bend * s(src), two fixed-point iterations
                float u = ox - margin - hx, v = oy - margin - hy, su = u, sv = v;
                for (int it = 0; it < 2; it++) { float s = Bendiness(su, sv); su = u - bendX * s; sv = v - bendY * s; }
                frame[oy * W + ox] = Sample(su + hx, sv + hy);
            }
        }
        if (cfg.Shadow) AddShadow(W, H);
        Marshal.Copy(frame, 0, cursorLayer.Bits, frame.Length);
        if (hanging.Count > 0)
        {
            var g = cursorLayer.G;
            foreach (var d in hanging)
            {
                float p = d.P, r, neck;
                if (p < 0.6f) { float e = p / 0.6f; r = d.R * e * (2 - e); neck = 0.35f * r; }
                else { float e = (p - 0.6f) / 0.4f; r = d.R; neck = r * (0.35f + 2.4f * e * e); }
                PointF a = Displace(d.A), c = Displace(new PointF(d.A.X, d.A.Y + neck + r));
                DrawDrop(g, a.X + margin, a.Y + margin, c.X + margin, c.Y + margin, r, r);
            }
            g.Flush();
        }
    }

    // Soft drop shadow: the frame's own alpha (so it follows the bend), shifted down-right,
    // box-blurred twice (~gaussian) and composited black *behind* the pointer.
    static int[] shBuf, shTmp;
    static int ShadowOff() { return (int)Math.Round(cfg.ShadowOffset * scale); }
    static int ShadowRad() { return Math.Max(1, (int)Math.Round(cfg.ShadowBlur * scale)); }
    static void AddShadow(int W, int H)
    {
        int n = W * H, off = ShadowOff(), rad = ShadowRad();
        if (shBuf == null || shBuf.Length != n) { shBuf = new int[n]; shTmp = new int[n]; }
        Array.Clear(shBuf, 0, n);
        for (int y = 0; y + off < H; y++) for (int x = 0; x + off < W; x++)
            shBuf[(y + off) * W + x + off] = (int)((uint)frame[y * W + x] >> 24);
        for (int pass = 0; pass < 2; pass++)
        {
            BoxLine(shBuf, shTmp, W, H, rad, 1, W);
            BoxLine(shTmp, shBuf, H, W, rad, W, 1);
        }
        int op = (int)(cfg.ShadowOpacity * 256);
        for (int i = 0; i < n; i++)
        {
            int sa = ((shBuf[i] & 255) * op) >> 8;
            if (sa == 0) continue;
            int px = frame[i], a = (int)((uint)px >> 24);
            if (a == 255) continue;
            int na = a + sa * (255 - a) / 255;
            frame[i] = (na << 24) | (px & 0xFFFFFF);
        }
    }

    static PointF Displace(PointF p)
    {
        float s = Bendiness(p.X - hx, p.Y - hy);
        return new PointF(p.X + bendX * s, p.Y + bendY * s);
    }

    static int Sample(float x, float y)
    {
        if (x <= -1 || y <= -1 || x >= sw || y >= sh) return 0;
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        float fx = x - x0, fy = y - y0;
        uint p00 = Px(x0, y0), p10 = Px(x0 + 1, y0), p01 = Px(x0, y0 + 1), p11 = Px(x0 + 1, y0 + 1);
        if ((p00 | p10 | p01 | p11) == 0) return 0;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        uint res = 0;
        for (int sh8 = 0; sh8 < 32; sh8 += 8)
        {
            float c = ((p00 >> sh8) & 255) * w00 + ((p10 >> sh8) & 255) * w10 + ((p01 >> sh8) & 255) * w01 + ((p11 >> sh8) & 255) * w11;
            res |= (uint)Math.Min(255, (int)(c + 0.5f)) << sh8;
        }
        return (int)res;
    }

    static uint Px(int x, int y) { return (x < 0 || y < 0 || x >= sw || y >= sh) ? 0 : (uint)src[y * sw + x]; }

    // ---- drips ----------------------------------------------------------------------------
    static void UpdateDrips(double t, float dt, float speed)
    {
        if (!cfg.Drips || anchors.Count == 0) { foreach (var f in falling) f.Layer.Hide(); falling.Clear(); hanging.Clear(); return; }
        bool moving = t - lastMoveT < 0.15;
        float rate = moving ? cfg.DripRate * (1 + speed / (500 * scale))
                   : (t - lastMoveT < cfg.IdleDripSeconds ? cfg.DripRate * 0.5f : 0);
        spawnAcc = Math.Min(spawnAcc + dt * rate, 1.5);
        while (spawnAcc >= 1)
        {
            spawnAcc -= 1;
            if (hanging.Count >= 3 || hanging.Count + falling.Count >= cfg.MaxDrips) break;
            hanging.Add(new Hanging { A = PickAnchor(), R = DripRadius() * (0.75f + 0.5f * (float)rnd.NextDouble()) });
        }
        float grow = 1 + speed / (700 * scale);
        for (int i = hanging.Count - 1; i >= 0; i--)
        {
            var d = hanging[i];
            d.P += dt * grow / 1.1f;
            if (d.P < 1) continue;
            hanging.RemoveAt(i);
            // detach: from now on it lives in screen space in its own small window
            PointF c = Displace(new PointF(d.A.X, d.A.Y + 2.75f * d.R + d.R));
            var f = new Falling
            {
                X = lastPt.X - hx + c.X, Y = lastPt.Y - hy + c.Y, VX = velX * 0.25f, VY = Math.Max(velY * 0.25f, 60 * scale), R = d.R,
                FallDist = (90 + 160 * (float)rnd.NextDouble()) * scale, Layer = GetDripLayer()
            };
            falling.Add(f);
        }
        float g = 1800 * scale;
        for (int i = falling.Count - 1; i >= 0; i--)
        {
            var f = falling[i];
            if (f.SplatT < 0)
            {
                f.VY += g * dt; f.VX *= (float)Math.Exp(-3 * dt);
                f.X += f.VX * dt; f.Y += f.VY * dt; f.Fallen += f.VY * dt;
                if (f.Fallen >= f.FallDist) f.SplatT = 0;
            }
            else if ((f.SplatT += dt) >= 0.4f) { f.Layer.Hide(); falling.RemoveAt(i); }
        }
    }

    static PointF PickAnchor()
    {
        float total = 0; foreach (var w in anchorWeights) total += w;
        float pick = (float)rnd.NextDouble() * total;
        for (int i = 0; i < anchors.Count; i++) if ((pick -= anchorWeights[i]) <= 0) return anchors[i];
        return anchors[anchors.Count - 1];
    }

    static Layer GetDripLayer()
    {
        foreach (var l in dripLayers) { bool used = false; foreach (var f in falling) if (f.Layer == l) used = true; if (!used) return l; }
        var n = new Layer(DripClass); dripLayers.Add(n); UpdateExclusions(); return n;
    }

    static void DrawFalling(Falling f)
    {
        int size = (int)Math.Ceiling(10 * f.R) + 4;
        var l = f.Layer; l.Ensure(size, size);
        float cx = size / 2f, cy = size / 2f, alpha;
        // the shape is quantised; between shape changes the window is only moved / faded (cheap)
        float e = 1 + (float)Math.Round(Math.Min(f.VY / (1200 * scale), 1.3f) * 8) / 8;
        float k = f.SplatT < 0 ? -1 : (float)Math.Round(Math.Min(f.SplatT / 0.08f, 1) * 6) / 6;
        int key = f.SplatT < 0 ? (int)(e * 8) : 1000 + (int)(k * 6);
        bool redraw = key != f.ShapeKey || l != f.DrawnLayer;
        if (redraw)
        {
            var g = l.G; g.Clear(Color.Transparent);
            if (f.SplatT < 0)
            {
                float rx = f.R / (float)Math.Sqrt(e), ry = f.R * e;
                DrawDrop(g, cx, cy - ry - f.R * 0.9f * (e - 0.6f), cx, cy, rx, ry, 0.06f);
            }
            else DrawDrop(g, cx, cy, cx, cy, f.R * (1.1f + 1.3f * k), f.R * (1 - 0.55f * k));
            g.Flush();
            f.ShapeKey = key; f.DrawnLayer = l;
        }
        if (f.SplatT < 0) alpha = f.Fallen > 0.7f * f.FallDist ? 1 - 0.4f * (f.Fallen / f.FallDist - 0.7f) / 0.3f : 1;
        else alpha = 0.6f * (1 - f.SplatT / 0.4f);
        l.Commit((int)(f.X - cx), (int)(f.Y - cy), (byte)Math.Max(0, Math.Min(255, alpha * 255)), redraw);
    }

    // glossy drop: a tapered neck from (ax,ay) into an ellipse at (cx,cy), plus a highlight
    static void DrawDrop(Graphics g, float ax, float ay, float cx, float cy, float rx, float ry, float tip = 0.45f)
    {
        using (var path = new GraphicsPath(FillMode.Winding))
        {
            path.AddEllipse(cx - rx, cy - ry, 2 * rx, 2 * ry);
            float dx = cx - ax, dy = cy - ay, len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len > 0.5f)
            {
                float nx = -dy / len, ny = dx / len, w0 = rx * tip, w1 = rx * 0.8f;
                path.AddPolygon(new[] { new PointF(ax + nx * w0, ay + ny * w0), new PointF(cx + nx * w1, cy + ny * w1),
                                        new PointF(cx - nx * w1, cy - ny * w1), new PointF(ax - nx * w0, ay - ny * w0) });
            }
            Color c = cfg.DripColor;
            int a = (int)(255 * cfg.DripOpacity);
            using (var b = new SolidBrush(Color.FromArgb(a, c.R * 3 / 4, c.G * 3 / 4, c.B * 3 / 4))) g.FillPath(b, path);
            // glossy body: lighter towards the upper left, darker at the rim
            using (var body = new GraphicsPath())
            {
                body.AddEllipse(cx - rx, cy - ry, 2 * rx, 2 * ry);
                using (var pg = new PathGradientBrush(body))
                {
                    pg.CenterPoint = new PointF(cx - rx * 0.3f, cy - ry * 0.35f);
                    pg.CenterColor = Color.FromArgb(a, Math.Min(255, c.R + 70), Math.Min(255, c.G + 70), Math.Min(255, c.B + 70));
                    pg.SurroundColors = new[] { Color.FromArgb(a, c.R / 2, c.G / 2, c.B / 2) };
                    g.FillPath(pg, body);
                }
            }
        }
        using (var hl = new SolidBrush(Color.FromArgb(200, 255, 255, 255)))
            g.FillEllipse(hl, cx - rx * 0.55f, cy - ry * 0.6f, Math.Max(1.2f, rx * 0.4f), Math.Max(1.2f, ry * 0.35f));
    }

    // ---- cursor shape extraction ----------------------------------------------------------
    // Returns premultiplied BGRA pixels of the real cursor, or null if it can't be drawn.
    static int[] CursorPixels(IntPtr hCursor, out int w, out int h, out int hx, out int hy)
    {
        w = h = hx = hy = 0;
        ICONINFO ii;
        if (!GetIconInfo(hCursor, out ii)) return null;
        try
        {
            hx = ii.xHotspot; hy = ii.yHotspot;
            int mw, mh;
            int[] mask = Bits(ii.hbmMask, out mw, out mh);
            if (mask == null) return null;
            int[] color = null, outPx;
            bool[] invert;
            if (ii.hbmColor != IntPtr.Zero)
            {
                int cw, ch;
                color = Bits(ii.hbmColor, out cw, out ch);
                if (color == null || cw != mw || ch > mh) return null;
                w = cw; h = ch;
            }
            else { w = mw; h = mh / 2; }
            int n = w * h;
            outPx = new int[n]; invert = new bool[n];
            bool hasAlpha = false;
            if (color != null) for (int i = 0; i < n; i++) if ((color[i] >> 24) != 0) { hasAlpha = true; break; }
            for (int i = 0; i < n; i++)
            {
                bool and = (mask[i] & 0xFFFFFF) != 0;
                if (color != null)
                {
                    uint c = (uint)color[i];
                    if (hasAlpha) outPx[i] = Premultiply(c);
                    else if (!and) outPx[i] = (int)(c | 0xFF000000);
                    else if ((c & 0xFFFFFF) != 0) invert[i] = true;
                }
                else
                {
                    bool xor = (mask[i + n] & 0xFFFFFF) != 0;
                    if (!and) outPx[i] = xor ? unchecked((int)0xFFFFFFFF) : unchecked((int)0xFF000000);
                    else if (xor) invert[i] = true;
                }
            }
            // Inverting pixels (I-beam etc.): draw black with a white halo so they read on any background.
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (invert[i]) { outPx[i] = unchecked((int)0xFF000000); continue; }
                if (((uint)outPx[i] >> 24) != 0) continue;
                for (int dy = -1; dy <= 1 && outPx[i] == 0; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int xx = x + dx, yy = y + dy;
                    if (xx >= 0 && yy >= 0 && xx < w && yy < h && invert[yy * w + xx]) { outPx[i] = unchecked((int)0xFFFFFFFF); break; }
                }
            }
            for (int i = 0; i < n; i++) if (((uint)outPx[i] >> 24) > 16) return outPx;
            return null; // blank shape: use the fallback arrow
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }

    static int[] Scale(int[] px, int w, int h, int f)
    {
        var o = new int[w * h * f * f];
        for (int y = 0; y < h * f; y++) for (int x = 0; x < w * f; x++) o[y * w * f + x] = px[(y / f) * w + x / f];
        return o;
    }

    static int Premultiply(uint c)
    {
        uint a = c >> 24, r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255;
        return (int)((a << 24) | ((r * a / 255) << 16) | ((g * a / 255) << 8) | (b * a / 255));
    }

    static int[] Bits(IntPtr hbm, out int w, out int h)
    {
        w = h = 0;
        var bm = new BITMAP();
        if (GetObject(hbm, Marshal.SizeOf(typeof(BITMAP)), ref bm) == 0) return null;
        w = bm.bmWidth; h = bm.bmHeight;
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var px = new int[w * h];
        IntPtr dc = GetDC(IntPtr.Zero);
        int lines = GetDIBits(dc, hbm, 0, (uint)h, px, ref bi, 0);
        ReleaseDC(IntPtr.Zero, dc);
        return lines == h ? px : null;
    }

    // Fallback: white arrow with a black outline, sized for the monitor DPI.
    static int[] ArrowPixels(uint dpi, out int w, out int h, out int hx, out int hy)
    {
        float k = dpi / 96f, pad = 2;
        var pts = new[] { new PointF(0, 0), new PointF(0, 17), new PointF(4, 13), new PointF(7, 19.5f),
                          new PointF(9.5f, 18.5f), new PointF(6.5f, 12), new PointF(12, 12) };
        for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(pad + 0.5f + pts[i].X * k, pad + 0.5f + pts[i].Y * k);
        w = (int)Math.Ceiling(13 * k + 2 * pad + 2); h = (int)Math.Ceiling(20.5f * k + 2 * pad + 2);
        hx = hy = (int)pad;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            using (var pen = new Pen(Color.Black, Math.Max(1f, k)) { LineJoin = LineJoin.Miter })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.FillPolygon(Brushes.White, pts);
                g.DrawPolygon(pen, pts);
            }
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            var px = new int[w * h];
            for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * w, w);
            bmp.UnlockBits(data);
            return px;
        }
    }

    // ---- windows --------------------------------------------------------------------------
    static WndProcDelegate wndProcRef = WndProc;
    static void RegisterClasses()
    {
        foreach (var name in new[] { ClassName, DripClass })
        {
            var wc = new WNDCLASSEX();
            wc.cbSize = Marshal.SizeOf(typeof(WNDCLASSEX));
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProcRef);
            wc.hInstance = GetModuleHandle(null);
            wc.lpszClassName = name;
            RegisterClassEx(ref wc);
        }
    }

    static IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        switch (m)
        {
            case 0x0084: return new IntPtr(-1);            // WM_NCHITTEST -> HTTRANSPARENT
            case 0x0021: return new IntPtr(3);             // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            case 0x007E: case 0x02E0: spriteCursor = new IntPtr(-1); break; // display / DPI change: re-render
            case 0x0312: if (w.ToInt32() == 1) Toggle(); return IntPtr.Zero;           // WM_HOTKEY
            case 0x0016: if (w != IntPtr.Zero) SysCursors.Restore(); return IntPtr.Zero; // WM_ENDSESSION
            case 0x0010: if (cursorLayer != null && h == cursorLayer.Hwnd) DestroyWindow(h); return IntPtr.Zero;
            case 0x0002: if (cursorLayer != null && h == cursorLayer.Hwnd) { SysCursors.Restore(); PostQuitMessage(0); } return IntPtr.Zero;
        }
        return DefWindowProc(h, m, w, l);
    }
}

// A click-through, no-activate, topmost, per-pixel-alpha window backed by a DIB that GDI+ can draw into.
class Layer : Native
{
    public IntPtr Hwnd, Bits;
    public int W, H, X, Y;
    public bool Shown;
    public Graphics G;
    IntPtr dc, dib, old;
    Bitmap bmp;

    public Layer(string cls)
    {
        const int exStyle = 0x80000 /*LAYERED*/ | 0x20 /*TRANSPARENT*/ | 0x8 /*TOPMOST*/ | 0x80 /*TOOLWINDOW*/ | 0x8000000 /*NOACTIVATE*/;
        Hwnd = CreateWindowEx(exStyle, cls, "BlobbyMouse", unchecked((int)0x80000000) /*WS_POPUP*/,
                              0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
    }

    public void Ensure(int w, int h)
    {
        if (w == W && h == H && dib != IntPtr.Zero) return;
        if (dib != IntPtr.Zero) { G.Dispose(); bmp.Dispose(); SelectObject(dc, old); DeleteObject(dib); DeleteDC(dc); }
        W = w; H = h;
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr screen = GetDC(IntPtr.Zero);
        dc = CreateCompatibleDC(screen);
        dib = CreateDIBSection(screen, ref bi, 0, out Bits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screen);
        old = SelectObject(dc, dib);
        bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, Bits);
        G = Graphics.FromImage(bmp);
        G.SmoothingMode = SmoothingMode.AntiAlias;
        G.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    byte lastAlpha;
    // contentChanged=false: only position/alpha are updated (no bitmap upload)
    public void Commit(int x, int y, byte alpha, bool contentChanged = true)
    {
        if (!contentChanged && Shown && x == X && y == Y && alpha == lastAlpha) return;
        X = x; Y = y; lastAlpha = alpha;
        var dst = new POINT { X = x, Y = y }; var src = new POINT();
        var size = new SIZE { cx = W, cy = H };
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 /*AC_SRC_ALPHA*/ };
        if (contentChanged) UpdateLayeredWindow(Hwnd, IntPtr.Zero, ref dst, ref size, dc, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
        else UpdateLayeredWindowPos(Hwnd, IntPtr.Zero, ref dst, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, 2);
        if (!Shown) Move(x, y);
    }

    public void Move(int x, int y)
    {
        X = x; Y = y;
        SetWindowPos(Hwnd, new IntPtr(-1) /*TOPMOST*/, x, y, 0, 0, 0x0001 /*NOSIZE*/ | 0x0010 /*NOACTIVATE*/ | 0x0200 | 0x0040 /*SHOWWINDOW*/);
        Shown = true;
    }

    public void Hide() { if (Shown) { ShowWindow(Hwnd, 0); Shown = false; } }
}

// Captures the screen around the pointer with our own overlay windows excluded, via the
// Magnification API (a hidden magnifier control with an exclusion filter list; its scaling
// callback hands us the source pixels). Plain BitBlt of the screen DC includes layered windows on
// this build, which would feed the glass its own image; display affinity is not used because
// Parsec must still see the overlay. Each grab blocks ~9 ms waiting for DWM (CPU cost ~0.1 ms),
// so it runs on its own thread and the UI thread always uses the latest finished frame.
class MagCapture : Native
{
    public bool Ok;
    readonly object lk = new object();
    readonly AutoResetEvent kick = new AutoResetEvent(false);
    readonly ManualResetEvent ready = new ManualResetEvent(false);
    IntPtr host, magWnd;
    MagCallback keep;
    int rqX, rqY, rqW, rqH, mw, mh, tw, th, seq;
    volatile int intervalMs = 80;
    bool want, got;
    IntPtr[] pendingExclude;
    int[] front, back, target;
    int fX, fY, fW, fH;

    public MagCapture()
    {
        var t = new Thread(Run) { IsBackground = true, Name = "glass-capture" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.WaitOne(5000);
    }

    void Run()
    {
        try
        {
            if (MagInitialize()) { keep = OnImage; Ok = CreateMag(64, 64); }
        }
        catch { Ok = false; }
        ready.Set();
        if (!Ok) return;
        var handles = new[] { kick.SafeWaitHandle.DangerousGetHandle() };
        MSG msg;
        while (true)
        {
            MsgWaitForMultipleObjects(1, handles, false, (uint)intervalMs, 0x04FF);
            while (PeekMessage(out msg, IntPtr.Zero, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
            IntPtr[] ex; int x, y, w, h; bool wnt;
            lock (lk) { ex = pendingExclude; pendingExclude = null; x = rqX; y = rqY; w = rqW; h = rqH; wnt = want; }
            if (ex != null) { exclude = ex; MagSetWindowFilterList(magWnd, 0 /*MW_FILTERMODE_EXCLUDE*/, ex.Length, ex); }
            if (!wnt || w <= 0 || h <= 0) continue;
            if (back == null || back.Length < w * h) back = new int[w * h];
            // Resizing a live magnifier control crashed inside Windows (AV in msvcrt under SetWindowPos),
            // so a new size gets a freshly created host + magnifier, with the exclusion list re-applied.
            if ((w != mw || h != mh) && !CreateMag(w, h)) continue;
            target = back; tw = w; th = h; got = false;
            MagSetWindowSource(magWnd, new RECT { L = x, T = y, R = x + w, B = y + h });
            target = null;
            if (got) lock (lk) { var tmp = front; front = back; back = tmp; fX = x; fY = y; fW = w; fH = h; seq++; }
        }
    }

    IntPtr[] exclude;
    bool CreateMag(int w, int h)
    {
        if (magWnd != IntPtr.Zero) DestroyWindow(magWnd);
        if (host != IntPtr.Zero) DestroyWindow(host);
        host = CreateWindowEx(0x80000 | 0x80 /*LAYERED|TOOLWINDOW*/, "Static", "BlobbyMouseMag", unchecked((int)0x80000000), 0, 0, w, h,
                              IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        SetLayeredWindowAttributes(host, 0, 255, 2);
        magWnd = CreateWindowEx(0, "Magnifier", "", 0x40000000 | 0x10000000 /*CHILD|VISIBLE*/, 0, 0, w, h,
                                host, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (magWnd == IntPtr.Zero || !MagSetImageScalingCallback(magWnd, keep)) { mw = mh = 0; return false; }
        if (exclude != null) MagSetWindowFilterList(magWnd, 0 /*MW_FILTERMODE_EXCLUDE*/, exclude.Length, exclude);
        mw = w; mh = h;
        return true;
    }

    bool OnImage(IntPtr hwnd, IntPtr srcData, MAGIMAGEHEADER sh, IntPtr dstData, MAGIMAGEHEADER dh, RECT unclipped, RECT clipped, IntPtr dirty)
    {
        if (target == null || sh.width < tw || sh.height < th) return true;
        for (int y = 0; y < th; y++) Marshal.Copy(srcData + (int)sh.offset + y * (int)sh.stride, target, y * tw, tw);
        got = true;
        return true;
    }

    public void Exclude(IntPtr[] wnds) { lock (lk) pendingExclude = wnds; kick.Set(); }

    // Ask for the region (x,y,w,h) to be grabbed every intervalMs; stop with Stop().
    public void Request(int x, int y, int w, int h, int ms)
    {
        bool sooner = ms < intervalMs;
        lock (lk) { rqX = x; rqY = y; rqW = w; rqH = h; want = true; }
        intervalMs = ms;
        if (sooner) kick.Set();
    }

    public void Stop() { lock (lk) { want = false; seq++; front = null; } }

    // Copies the newest frame into buf if it is newer than lastSeq. Returns its sequence number.
    public int Latest(int lastSeq, ref int[] buf, out int x, out int y, out int w, out int h)
    {
        lock (lk)
        {
            x = fX; y = fY; w = fW; h = fH;
            if (front == null) return -1;
            if (seq != lastSeq)
            {
                if (buf == null || buf.Length < w * h) buf = new int[w * h];
                Array.Copy(front, buf, w * h);
            }
            return seq;
        }
    }
}
// Blanks / restores the standard Windows pointers (system-wide for this session). Before blanking,
// copies of the real shapes are cached under the shared handle values GetCursorInfo reports
// (those values stay the same after SetSystemCursor, only the image changes).
class SysCursors : Native
{
    static readonly uint[] Ids = { 32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651, 32671, 32672 };
    public static bool Hidden;
    public static readonly Dictionary<IntPtr, IntPtr> Cache = new Dictionary<IntPtr, IntPtr>();

    public static void Hide()
    {
        foreach (var c in Cache.Values) DestroyCursor(c);
        Cache.Clear();
        foreach (var id in Ids)
        {
            IntPtr h = LoadCursor(IntPtr.Zero, (int)id);
            if (h != IntPtr.Zero && !Cache.ContainsKey(h)) { IntPtr copy = CopyIcon(h); if (copy != IntPtr.Zero) Cache[h] = copy; }
        }
        var and = new byte[128]; var xor = new byte[128];
        for (int i = 0; i < and.Length; i++) and[i] = 0xFF;
        Hidden = true;
        foreach (var id in Ids)
        {
            IntPtr blank = CreateCursor(GetModuleHandle(null), 0, 0, 32, 32, and, xor);
            if (blank != IntPtr.Zero && !SetSystemCursor(blank, id)) DestroyCursor(blank);
        }
        BlobbyMouse.Log("system pointers hidden");
    }

    public static void Restore()
    {
        SystemParametersInfo(0x0057 /*SPI_SETCURSORS*/, 0, IntPtr.Zero, 0);
        if (Hidden) BlobbyMouse.Log("system pointers restored");
        Hidden = false;
    }
}

// Settings from BlobbyMouse.ini (key = value). Written with defaults if missing; re-read when it changes.
class Config
{
    public bool Shadow = true, Bend = true, Drips = false, Glass = true, HideSystemCursorInParsec = false;
    public string Hotkey = "Ctrl+Alt+M";
    public float PointerScale = 2, GlassStrength = 2.2f, GlassTintAmount = 0.08f, GlassOutline = 0.35f, GlassBevel = 0.35f, GlassFrost = 0.6f, ShadowOpacity = 0.35f, ShadowBlur = 4f, ShadowOffset = 3f;
    public Color GlassTint = Color.FromArgb(0xD8, 0xF0, 0xFF);
    public float BendStrength = 1, DripRate = 1, DripSize = 1, DripOpacity = 0.85f, IdleDripSeconds = 4;
    public int MaxDrips = 10;
    public Color DripColor = Color.FromArgb(0xB0, 0x00, 0x1A);
    string path; DateTime stamp;

    const string Defaults =
@"; BlobbyMouse settings - saved changes apply within a second.
[BlobbyMouse]
; Toggles the glass pointer on (and hides the Windows pointer) regardless of Parsec; again = automatic.
Hotkey = Ctrl+Alt+M
; Also hide the Windows pointer automatically during Parsec sessions (0 = only in manual mode)
HideSystemCursorInParsec = 0
; Size of the drawn pointer relative to the real one (tip stays on the hotspot).
PointerScale = 2.0
; Solid glass: the pointer refracts whatever is underneath it.
Glass = 1
; refraction amount: 0 (flat window) .. 3 (very thick lens)
GlassStrength = 2.2
; outline darkness: 0 (none) .. 1 (strong dark rim + light inner line)
GlassOutline = 0.35
; how far in from the edge the glass curves: 0.1 (flat slab, thin bevel) .. 1 (fully domed)
GlassBevel = 0.35
; frosted blur of what's seen through the glass: 0 (clear) .. 1 (soft) .. 3 (heavily frosted)
GlassFrost = 0.6
; soft drop shadow behind the pointer
Shadow = 1
; 0..1 darkness, blur radius and down-right offset (in 100%-scale pixels)
ShadowOpacity = 0.35
ShadowBlur = 4
ShadowOffset = 3
; colour the glass is tinted with, and how much (0..1)
GlassTint = #D8F0FF
GlassTintAmount = 0.08
; Jelly bend: the pointer body lags and wobbles behind motion (tip stays on the hotspot).
Bend = 1
; 0.2 (subtle) .. 2 (very floppy)
BendStrength = 1.0
; Liquid drips that form under the pointer, fall and splat.
Drips = 0
; #RRGGBB or a colour name (e.g. #B0001A deep red, #39FF14 slime green)
DripColor = #B0001A
; 0..1
DripOpacity = 0.85
; drips per second when moving slowly (more when moving fast, half when still)
DripRate = 1.0
; size multiplier
DripSize = 1.0
; keep dripping this many seconds after the pointer stops (0 = only while moving)
IdleDripSeconds = 4
; most drips alive at once
MaxDrips = 10
";

    public void Load(string p)
    {
        path = p;
        try { if (!File.Exists(p)) File.WriteAllText(p, Defaults); } catch { }
        Read();
    }

    public bool ReloadIfChanged()
    {
        try { if (File.GetLastWriteTimeUtc(path) == stamp) return false; } catch { return false; }
        Read();
        return true;
    }

    void Read()
    {
        try
        {
            stamp = File.GetLastWriteTimeUtc(path);
            foreach (var raw in File.ReadAllLines(path))
            {
                int eq = raw.IndexOf('=');
                if (eq < 0 || raw.TrimStart().StartsWith(";")) continue;
                string k = raw.Substring(0, eq).Trim().ToLowerInvariant(), v = raw.Substring(eq + 1).Trim();
                float f;
                bool num = float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f);
                switch (k)
                {
                    case "bend": Bend = v != "0" && v.ToLowerInvariant() != "false" && v.ToLowerInvariant() != "off"; break;
                    case "drips": Drips = v != "0" && v.ToLowerInvariant() != "false" && v.ToLowerInvariant() != "off"; break;
                    case "bendstrength": if (num) BendStrength = Clamp(f, 0, 3); break;
                    case "driprate": if (num) DripRate = Clamp(f, 0, 20); break;
                    case "dripsize": if (num) DripSize = Clamp(f, 0.3f, 4); break;
                    case "dripopacity": if (num) DripOpacity = Clamp(f, 0.05f, 1); break;
                    case "idledripseconds": if (num) IdleDripSeconds = Clamp(f, 0, 3600); break;
                    case "maxdrips": if (num) MaxDrips = (int)Clamp(f, 0, 40); break;
                    case "hotkey": if (v.Length > 0) Hotkey = v; break;
                    case "hidesystemcursorinparsec": HideSystemCursorInParsec = v != "0" && v.ToLowerInvariant() != "false" && v.ToLowerInvariant() != "off"; break;
                    case "glass": Glass = v != "0" && v.ToLowerInvariant() != "false" && v.ToLowerInvariant() != "off"; break;
                    case "pointerscale": if (num) PointerScale = Clamp(f, 0.5f, 4); break;
                    case "glassstrength": if (num) GlassStrength = Clamp(f, 0, 5); break;
                    case "glassoutline": if (num) GlassOutline = Clamp(f, 0, 1); break;
                    case "glassbevel": if (num) GlassBevel = Clamp(f, 0.05f, 1); break;
                    case "glassfrost": if (num) GlassFrost = Clamp(f, 0, 5); break;
                    case "shadow": Shadow = v != "0"; break;
                    case "shadowopacity": if (num) ShadowOpacity = Clamp(f, 0, 1); break;
                    case "shadowblur": if (num) ShadowBlur = Clamp(f, 0.5f, 20); break;
                    case "shadowoffset": if (num) ShadowOffset = Clamp(f, 0, 20); break;
                    case "glasstintamount": if (num) GlassTintAmount = Clamp(f, 0, 1); break;
                    case "glasstint": try { GlassTint = ColorTranslator.FromHtml(v); } catch { } break;
                    case "dripcolor": try { DripColor = ColorTranslator.FromHtml(v); } catch { } break;
                }
            }
        }
        catch { }
    }

    static float Clamp(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }
}

// Decides whether a Parsec guest is connected by tailing the Parsec host log.
// A session logs "<user> connected." / "<user> disconnected." and, while streaming, a
// "[n] FPS:..." line every 1-7 s. Active = an FPS/connect line within the last 20 s that is
// newer than the last disconnect. Any error -> inactive (fail safe: hide).
class SessionDetector
{
    const int GraceSeconds = 20;
    static readonly Regex Line = new Regex(@"^\[\w (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] (.*)$");
    static readonly Regex Fps = new Regex(@"^\[\d+\] FPS:");
    long pos;
    string path;
    DateTime lastAlive = DateTime.MinValue, lastGone = DateTime.MinValue;

    public bool IsActive()
    {
        try { Poll(); }
        catch { pos = 0; return false; }
        DateTime now = DateTime.Now;
        return lastAlive > lastGone && (now - lastAlive).TotalSeconds < GraceSeconds && lastAlive < now.AddMinutes(1);
    }

    void Poll()
    {
        string p = FindLog();
        if (p != path) { path = p; pos = 0; }
        if (path == null) return;
        long len = new FileInfo(path).Length;
        if (len < pos) pos = 0;                         // rotated (log.txt -> log.1.txt) or truncated
        if (pos == 0 && len > 65536) pos = len - 65536; // only recent history matters
        if (len == pos) return;
        byte[] buf;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.Seek(pos, SeekOrigin.Begin);
            buf = new byte[Math.Min(len - pos, 1 << 20)];
            int read = 0, r;
            while (read < buf.Length && (r = fs.Read(buf, read, buf.Length - read)) > 0) read += r;
            int end = Array.LastIndexOf(buf, (byte)'\n', read - 1);
            if (end < 0) return;                        // wait for a complete line
            pos += end + 1;
            foreach (var raw in Encoding.UTF8.GetString(buf, 0, end).Split('\n')) Parse(raw.TrimEnd('\r'));
        }
    }

    void Parse(string s)
    {
        var m = Line.Match(s);
        if (!m.Success) return;
        DateTime t;
        if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) return;
        string msg = m.Groups[2].Value;
        if (msg.EndsWith(" disconnected.") || msg.StartsWith("===== Parsec:")) { if (t >= lastGone) lastGone = t; }
        else if (msg.EndsWith(" connected.") || Fps.IsMatch(msg)) { if (t >= lastAlive) lastAlive = t; }
    }

    static string FindLog()
    {
        string a = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Parsec\log.txt");
        string b = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Parsec\log.txt");
        bool ea = File.Exists(a), eb = File.Exists(b);
        if (ea && eb) return File.GetLastWriteTimeUtc(a) >= File.GetLastWriteTimeUtc(b) ? a : b;
        return ea ? a : eb ? b : null;
    }
}

class Native
{
    public delegate IntPtr WndProcDelegate(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX { public int cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    public struct POINT { public int X, Y; }
    public struct SIZE { public int cx, cy; }
    public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    public struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public POINT pt; }
    public struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    public struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public short bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    public struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string n);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void PostQuitMessage(int c);
    [DllImport("user32.dll")] public static extern uint MsgWaitForMultipleObjects(uint n, IntPtr[] h, bool all, uint ms, uint mask);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint rm);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr h, out ICONINFO ii);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern int GetSystemMetricsForDpi(int i, uint dpi);
    [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pt, ref SIZE sz, IntPtr src,
        ref POINT srcPt, int key, ref BLENDFUNCTION bf, int flags);
    public struct RECT { public int L, T, R, B; }
#pragma warning disable 649
    public struct MAGIMAGEHEADER { public uint width, height; public Guid format; public uint stride, offset; public UIntPtr cbSize; }
#pragma warning restore 649
    public delegate bool MagCallback(IntPtr hwnd, IntPtr src, MAGIMAGEHEADER sh, IntPtr dst, MAGIMAGEHEADER dh, RECT unclipped, RECT clipped, IntPtr dirty);
    [DllImport("Magnification.dll")] public static extern bool MagInitialize();
    [DllImport("Magnification.dll")] public static extern bool MagSetWindowSource(IntPtr h, RECT r);
    [DllImport("Magnification.dll")] public static extern bool MagSetWindowFilterList(IntPtr h, int mode, int count, IntPtr[] list);
    [DllImport("Magnification.dll")] public static extern bool MagSetImageScalingCallback(IntPtr h, MagCallback cb);
    [DllImport("user32.dll")] public static extern IntPtr LoadCursor(IntPtr h, int id);
    [DllImport("user32.dll")] public static extern IntPtr CopyIcon(IntPtr h);
    [DllImport("user32.dll")] public static extern bool DestroyCursor(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CreateCursor(IntPtr inst, int x, int y, int w, int h, byte[] and, byte[] xor);
    [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr h, uint id);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint a, uint b, IntPtr c, uint d);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr d);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")] public static extern bool GetUserObjectInformation(IntPtr o, int index, byte[] info, uint len, out uint needed);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, int key, byte a, int f);
    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")] public static extern bool UpdateLayeredWindowPos(IntPtr h, IntPtr dst, ref POINT pt,
        IntPtr sz, IntPtr src, IntPtr srcPt, int key, ref BLENDFUNCTION bf, int flags);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] public static extern int GetObject(IntPtr o, int size, ref BITMAP bm);
    [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bm, uint start, uint lines, [Out] int[] bits, ref BITMAPINFOHEADER bi, uint usage);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr sec, uint off);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWaitableTimerExW(IntPtr sa, string name, uint flags, uint access);
    [DllImport("kernel32.dll")] public static extern bool SetWaitableTimer(IntPtr t, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
}
