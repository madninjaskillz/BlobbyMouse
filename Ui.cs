// Tray icon, settings window and their custom-drawn controls. All of this runs on its own STA thread
// so menus and dialogs never stall the 8 ms overlay loop; it talks to the overlay by posting window
// messages (BlobbyMouse.Cmd*) and by editing BlobbyMouse.ini, which the overlay re-reads within ~0.1 s.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class Ui
{
    public const string Version = "1.1";
    public const string RepoUrl = "https://github.com/madninjaskillz/BlobbyMouse";
    public static volatile bool RecordingHotkey;
    public static string IniPath;
    static Thread thread;
    static Control marshal;
    static Tray tray;
    static SettingsForm settings;
    static readonly ManualResetEvent started = new ManualResetEvent(false);

    public static void Start(string iniPath, bool openSettings)
    {
        IniPath = iniPath;
        thread = new Thread(() => Run(openSettings)) { IsBackground = true, Name = "ui" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        started.WaitOne(5000);
    }

    static void Run(bool openSettings)
    {
        try
        {
            try { Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); } catch { }
            marshal = new Control();
            marshal.CreateControl();
            IntPtr force = marshal.Handle;
            tray = new Tray();
            started.Set();
            if (openSettings) ShowSettingsNow();
            Application.Run();
        }
        catch (Exception e) { BlobbyMouse.Log("ui: " + e); started.Set(); }
    }

    // called on the overlay thread when the app exits: remove the tray icon cleanly
    public static void Stop()
    {
        var m = marshal; marshal = null;
        if (m == null) return;
        try
        {
            var done = new ManualResetEvent(false);
            m.BeginInvoke((MethodInvoker)delegate
            {
                try { if (settings != null && !settings.IsDisposed) settings.Close(); if (tray != null) tray.Dispose(); } catch { }
                done.Set();
                Application.ExitThread();
            });
            done.WaitOne(2000);
        }
        catch { }
    }

    public static void ShowSettings()
    {
        var m = marshal;
        if (m != null) try { m.BeginInvoke((MethodInvoker)ShowSettingsNow); } catch { }
    }

    static void ShowSettingsNow()
    {
        if (settings == null || settings.IsDisposed) { settings = new SettingsForm(); settings.Show(); }
        else { if (settings.WindowState == FormWindowState.Minimized) settings.WindowState = FormWindowState.Normal; }
        settings.Activate();
        SetForegroundWindow(settings.Handle);
    }

    public static void Post(uint cmd) { PostMessage(BlobbyMouse.OverlayHwnd, cmd, IntPtr.Zero, IntPtr.Zero); }

    // Open a file or URL through Explorer, so the program it starts doesn't inherit our uiAccess token.
    public static void OpenExternal(string target)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = false }); }
        catch (Exception e) { BlobbyMouse.Log("open " + target + ": " + e.Message); }
    }

    public static float SystemScale() { try { return GetDpiForSystem() / 96f; } catch { return 1; } }

    public static Font F(float px, float s, bool semibold = false)
    {
        return new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", px * s, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    // ---- Start with Windows (shortcut in the user's Startup folder) -------------------------
    public static string StartupShortcut { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "BlobbyMouse.lnk"); } }
    public static bool StartWithWindows
    {
        get { return File.Exists(StartupShortcut); }
        set
        {
            try
            {
                if (!value) { if (File.Exists(StartupShortcut)) File.Delete(StartupShortcut); return; }
                // the installed (signed, uiAccess) copy if there is one, else whatever is running
                string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"BlobbyMouse\BlobbyMouse.exe");
                if (!File.Exists(exe)) exe = Process.GetCurrentProcess().MainModule.FileName;
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { StartupShortcut });
                Type lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { exe });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { BlobbyMouse.DataDir });
                lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "BlobbyMouse glass pointer overlay" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                Marshal.FinalReleaseComObject(lnk); Marshal.FinalReleaseComObject(sh);
            }
            catch (Exception e) { BlobbyMouse.Log("startup shortcut: " + e.Message); }
        }
    }

    // ---- hotkeys ------------------------------------------------------------------------------
    public static string FormatHotkey(int mods, int vk)
    {
        var parts = new List<string>();
        if ((mods & 2) != 0) parts.Add("Ctrl");
        if ((mods & 1) != 0) parts.Add("Alt");
        if ((mods & 4) != 0) parts.Add("Shift");
        if ((mods & 8) != 0) parts.Add("Win");
        string key;
        if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) key = ((char)vk).ToString();
        else if (vk >= 0x70 && vk <= 0x87) key = "F" + (vk - 0x6F);
        else key = ((Keys)vk).ToString();
        parts.Add(key);
        return string.Join("+", parts.ToArray());
    }

    // null = free; otherwise a warning about who else has it
    public static string HotkeyConflict(string hk)
    {
        int mods, vk;
        if (!BlobbyMouse.ParseHotkey(hk, out mods, out vk)) return "BlobbyMouse can't use that key.";
        if (BlobbyMouse.IsActiveHotkey(mods, vk))
            return BlobbyMouse.HotkeyViaHook ? "Another app registered this too; BlobbyMouse takes it over." : null;
        if (RegisterHotKey(IntPtr.Zero, 0xB10B, (uint)(mods | 0x4000), (uint)vk)) { UnregisterHotKey(IntPtr.Zero, 0xB10B); return null; }
        return "Used by another app; BlobbyMouse will take it over (that app stops seeing it).";
    }

    // ---- icon -----------------------------------------------------------------------------------
    // A small glass arrow with a blob; dark outline + light body so it reads on light and dark taskbars.
    public static Bitmap DrawLogo(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float s = size / 20f;
            var pts = new[] { new PointF(3, 1.2f), new PointF(3, 16.6f), new PointF(6.9f, 13.2f), new PointF(9.6f, 18.8f),
                              new PointF(12.3f, 17.6f), new PointF(9.7f, 12.1f), new PointF(14.6f, 12.1f) };
            for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(pts[i].X * s, pts[i].Y * s);
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(pts);
                if (size >= 24)
                    using (var sh = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                    { g.TranslateTransform(0.6f * s, 0.8f * s); g.FillPath(sh, path); g.ResetTransform(); }
                using (var b = new LinearGradientBrush(new RectangleF(0, 0, size, size), Color.FromArgb(255, 240, 252, 255), Color.FromArgb(255, 70, 160, 235), 65f))
                    g.FillPath(b, path);
                var st = g.Save(); g.SetClip(path);
                using (var hl = new SolidBrush(Color.FromArgb(150, 255, 255, 255))) g.FillEllipse(hl, -4 * s, -6 * s, 11 * s, 14 * s);
                g.Restore(st);
                using (var pen = new Pen(Color.FromArgb(255, 12, 36, 68), Math.Max(1.1f, size / 15f)) { LineJoin = LineJoin.Round })
                    g.DrawPath(pen, path);
            }
            if (size >= 20)
            {
                var r = new RectangleF(12.4f * s, 12.9f * s, 6.4f * s, 6.4f * s);
                using (var b = new LinearGradientBrush(r, Color.FromArgb(255, 110, 200, 255), Color.FromArgb(255, 10, 92, 214), 60f)) g.FillEllipse(b, r);
                using (var hl = new SolidBrush(Color.FromArgb(220, 255, 255, 255))) g.FillEllipse(hl, r.X + r.Width * 0.22f, r.Y + r.Height * 0.2f, r.Width * 0.3f, r.Height * 0.26f);
                using (var pen = new Pen(Color.FromArgb(255, 12, 36, 68), Math.Max(1f, size / 22f))) g.DrawEllipse(pen, r);
            }
        }
        return bmp;
    }

    // An Icon with alpha, built as an in-memory .ico holding one PNG image.
    public static Icon AppIcon(int size)
    {
        using (var bmp = DrawLogo(size))
        using (var png = new MemoryStream())
        {
            bmp.Save(png, ImageFormat.Png);
            var ico = new MemoryStream();
            var w = new BinaryWriter(ico);
            w.Write((short)0); w.Write((short)1); w.Write((short)1);
            w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32); w.Write((int)png.Length); w.Write(22);
            w.Write(png.ToArray()); w.Flush(); ico.Position = 0;
            return new Icon(ico);
        }
    }

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr h, string app, string list);
}

// Light / dark palette following the Windows app theme (BLOBBYMOUSE_THEME=dark|light overrides).
class Theme
{
    public bool Dark;
    public Color Bg, Card, Border, Text, Sub, Disabled, Accent, OnAccent, Track, Thumb, Hover, Warn;

    public static Theme Get()
    {
        bool dark = false;
        string o = Environment.GetEnvironmentVariable("BLOBBYMOUSE_THEME");
        if (o == "dark") dark = true;
        else if (o != "light")
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    dark = v is int && (int)v == 0;
                }
            }
            catch { }
        var t = new Theme { Dark = dark };
        if (dark)
        {
            t.Bg = C(0x202020); t.Card = C(0x2B2B2B); t.Border = C(0x3B3B3B); t.Text = C(0xF2F2F2); t.Sub = C(0xA8A8A8);
            t.Disabled = C(0x6A6A6A); t.Accent = C(0x60CDFF); t.OnAccent = C(0x002036); t.Track = C(0x5A5A5A); t.Thumb = C(0x454545);
            t.Hover = C(0x353535); t.Warn = C(0xFCE100);
        }
        else
        {
            t.Bg = C(0xF3F3F3); t.Card = C(0xFFFFFF); t.Border = C(0xE3E3E3); t.Text = C(0x1A1A1A); t.Sub = C(0x5F5F5F);
            t.Disabled = C(0xA0A0A0); t.Accent = C(0x005FB8); t.OnAccent = C(0xFFFFFF); t.Track = C(0x8A8A8A); t.Thumb = C(0xFFFFFF);
            t.Hover = C(0xF0F0F0); t.Warn = C(0x9D5D00);
        }
        return t;
    }
    static Color C(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d < 1) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// ---- tray -----------------------------------------------------------------------------------------
class Tray : IDisposable
{
    readonly NotifyIcon ni;
    readonly ContextMenuStrip menu;
    readonly ToolStripMenuItem miManual, miAuto, miPointy, miStartup;
    readonly System.Windows.Forms.Timer tipTimer, clickTimer;
    Theme T;

    public Tray()
    {
        T = Theme.Get();
        float s = Ui.SystemScale();
        menu = new ContextMenuStrip { Renderer = new MenuRenderer(T), ShowImageMargin = true, ShowCheckMargin = false,
                                      ImageScalingSize = new Size((int)(16 * s), (int)(16 * s)), Font = Ui.F(13, s) };
        var header = new ToolStripMenuItem("BlobbyMouse " + Ui.Version) { Enabled = false, Font = Ui.F(13, s, true) };
        miManual = new ToolStripMenuItem("Glass pointer on (manual)", null, (o, e) => Ui.Post(BlobbyMouse.CmdToggle));
        miAuto = new ToolStripMenuItem("Automatic (Parsec) mode", null, (o, e) => Ui.Post(BlobbyMouse.CmdAutomatic));
        miPointy = new ToolStripMenuItem("Pointy mode", null, (o, e) =>
        {
            var c = Config.FromFile(Ui.IniPath);
            IniFile.Set(Ui.IniPath, new Dictionary<string, string> { { "Pointy", c.Pointy ? "0" : "1" } });
        });
        var miSettings = new ToolStripMenuItem("Settings…", null, (o, e) => Ui.ShowSettings()) { Font = Ui.F(13, s, true) };
        var miFile = new ToolStripMenuItem("Open settings file", null, (o, e) => Ui.OpenExternal(Ui.IniPath));
        var miRestore = new ToolStripMenuItem("Restore Windows pointer", null, (o, e) => Ui.Post(BlobbyMouse.CmdRestore));
        miStartup = new ToolStripMenuItem("Start with Windows", null, (o, e) => Ui.StartWithWindows = !Ui.StartWithWindows);
        var miAbout = new ToolStripMenuItem("About / GitHub…", null, (o, e) => Ui.OpenExternal(Ui.RepoUrl));
        var miExit = new ToolStripMenuItem("Exit", null, (o, e) => Ui.Post(0x0010 /*WM_CLOSE*/));
        menu.Items.AddRange(new ToolStripItem[] { header, new ToolStripSeparator(), miManual, miAuto, miPointy, new ToolStripSeparator(),
            miSettings, miFile, miRestore, miStartup, new ToolStripSeparator(), miAbout, miExit });
        foreach (ToolStripItem it in menu.Items) { it.Padding = new Padding(0, (int)(3 * s), 0, (int)(3 * s)); }
        menu.Opening += (o, e) => RefreshChecks();

        ni = new NotifyIcon { Icon = Ui.AppIcon(SystemInformation.SmallIconSize.Width), Text = "BlobbyMouse", ContextMenuStrip = menu, Visible = true };
        clickTimer = new System.Windows.Forms.Timer { Interval = SystemInformation.DoubleClickTime };
        clickTimer.Tick += (o, e) => { clickTimer.Stop(); Ui.Post(BlobbyMouse.CmdToggle); };
        ni.MouseClick += (o, e) => { if (e.Button == MouseButtons.Left) { clickTimer.Stop(); clickTimer.Start(); } };
        ni.MouseDoubleClick += (o, e) => { if (e.Button == MouseButtons.Left) { clickTimer.Stop(); Ui.ShowSettings(); } };
        tipTimer = new System.Windows.Forms.Timer { Interval = 500 };
        tipTimer.Tick += (o, e) => { string t = StatusText(); if (ni.Text != t) ni.Text = t; };
        tipTimer.Start();
    }

    public ContextMenuStrip Menu { get { return menu; } }
    public void RefreshChecks()
    {
        miManual.Checked = BlobbyMouse.manualOn;
        miAuto.Checked = !BlobbyMouse.manualOn;
        miPointy.Checked = Config.FromFile(Ui.IniPath).Pointy;
        miStartup.Checked = Ui.StartWithWindows;
    }

    public static string StatusText()
    {
        if (BlobbyMouse.manualOn) return "BlobbyMouse – manual (glass pointer on)";
        return BlobbyMouse.parsecActive ? "BlobbyMouse – automatic (Parsec connected)" : "BlobbyMouse – automatic (Parsec idle)";
    }

    public void Dispose() { tipTimer.Stop(); clickTimer.Stop(); ni.Visible = false; ni.Dispose(); menu.Dispose(); }
}

class MenuRenderer : ToolStripProfessionalRenderer
{
    readonly Theme T;
    public MenuRenderer(Theme t) : base(new MenuColors(t)) { T = t; RoundedEdges = false; }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? T.Text : T.Sub;
        base.OnRenderItemText(e);
    }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle; var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = r.Width;
        using (var p = new Pen(T.Accent, Math.Max(1.5f, w / 8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            g.DrawLines(p, new[] { new PointF(r.X + w * 0.18f, r.Y + w * 0.52f), new PointF(r.X + w * 0.42f, r.Y + w * 0.75f), new PointF(r.X + w * 0.84f, r.Y + w * 0.28f) });
    }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using (var p = new Pen(T.Border)) e.Graphics.DrawLine(p, 4, y, e.Item.Width - 4, y);
    }
}

class MenuColors : ProfessionalColorTable
{
    readonly Theme T;
    public MenuColors(Theme t) { T = t; UseSystemColors = false; }
    Color Menu { get { return T.Dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249); } }
    public override Color ToolStripDropDownBackground { get { return Menu; } }
    public override Color ImageMarginGradientBegin { get { return Menu; } }
    public override Color ImageMarginGradientMiddle { get { return Menu; } }
    public override Color ImageMarginGradientEnd { get { return Menu; } }
    public override Color MenuBorder { get { return T.Border; } }
    public override Color MenuItemBorder { get { return T.Hover; } }
    public override Color MenuItemSelected { get { return T.Dark ? Color.FromArgb(60, 60, 60) : Color.FromArgb(232, 232, 232); } }
    public override Color MenuItemSelectedGradientBegin { get { return MenuItemSelected; } }
    public override Color MenuItemSelectedGradientEnd { get { return MenuItemSelected; } }
    public override Color CheckBackground { get { return Menu; } }
    public override Color CheckSelectedBackground { get { return MenuItemSelected; } }
    public override Color CheckPressedBackground { get { return MenuItemSelected; } }
    public override Color SeparatorDark { get { return T.Border; } }
    public override Color SeparatorLight { get { return T.Border; } }
}

// ---- ini editing that keeps the user's own text ----------------------------------------------------
static class IniFile
{
    // Replace (or append) only the given keys; comments, order and every other line stay as they are.
    public static void Set(string path, Dictionary<string, string> values)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var lines = new List<string>(File.Exists(path) ? File.ReadAllLines(path) : new string[0]);
                foreach (var kv in values)
                {
                    bool done = false;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        string l = lines[i]; int eq = l.IndexOf('=');
                        if (eq < 0 || l.TrimStart().StartsWith(";")) continue;
                        if (string.Equals(l.Substring(0, eq).Trim(), kv.Key, StringComparison.OrdinalIgnoreCase))
                        { lines[i] = kv.Key + " = " + kv.Value; done = true; }
                    }
                    if (!done) lines.Add(kv.Key + " = " + kv.Value);
                }
                File.WriteAllLines(path, lines.ToArray());
                return;
            }
            catch (IOException) { Thread.Sleep(30); }
        }
    }

    public static string Format(object v)
    {
        if (v is bool) return (bool)v ? "1" : "0";
        if (v is float) return ((float)v).ToString("0.###", CultureInfo.InvariantCulture);
        if (v is int) return ((int)v).ToString(CultureInfo.InvariantCulture);
        if (v is Color) { var c = (Color)v; return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }
        return Convert.ToString(v, CultureInfo.InvariantCulture);
    }
}

// ---- settings window --------------------------------------------------------------------------------
class SettingsForm : Form
{
    readonly Theme T;
    readonly float S;
    Config work;
    DateTime knownStamp;
    readonly Dictionary<string, string> pending = new Dictionary<string, string>();
    readonly List<Row> rows = new List<Row>();
    readonly Dictionary<string, Func<bool>> enabledWhen = new Dictionary<string, Func<bool>>();
    readonly Panel scroll, header, footer;
    readonly List<Card> cards = new List<Card>();
    Card cGeneral, cGlass, cShadow, cMotion, cPointy, cDrips, cPreview;
    readonly PreviewPanel preview;
    HotkeyRow hotkeyRow;
    readonly System.Windows.Forms.Timer flushTimer, watchTimer;
    string status = "";

    public SettingsForm()
    {
        T = Theme.Get();
        S = Ui.SystemScale();
        work = Config.FromFile(Ui.IniPath);
        knownStamp = File.Exists(Ui.IniPath) ? File.GetLastWriteTimeUtc(Ui.IniPath) : DateTime.MinValue;
        Text = "BlobbyMouse settings";
        Icon = Ui.AppIcon((int)(32 * S));
        BackColor = T.Bg; ForeColor = T.Text;
        Font = Ui.F(14, S);
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        var wa = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size(Math.Min((int)(1150 * S), wa.Width - 40), Math.Min((int)(990 * S), wa.Height - 40));
        MinimumSize = new Size((int)(440 * S), (int)(420 * S));
        DoubleBuffered = true;

        header = new HeaderPanel(this) { Dock = DockStyle.Top, Height = (int)(74 * S), BackColor = T.Bg };
        footer = new Panel { Dock = DockStyle.Bottom, Height = (int)(64 * S), BackColor = T.Bg };
        scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = T.Bg };
        Controls.Add(scroll); Controls.Add(footer); Controls.Add(header);

        var bReset = new FlatButton(T, S, "Reset all to defaults", false) { Width = (int)(190 * S) };
        bReset.Click += (o, e) => ResetKeys(AllKeys());
        var bFile = new FlatButton(T, S, "Open settings file", false) { Width = (int)(170 * S) };
        bFile.Click += (o, e) => Ui.OpenExternal(Ui.IniPath);
        var bClose = new FlatButton(T, S, "Close", true) { Width = (int)(110 * S) };
        bClose.Click += (o, e) => Close();
        footer.Controls.AddRange(new Control[] { bReset, bFile, bClose });
        footer.Resize += (o, e) =>
        {
            int pad = (int)(20 * S), h = (int)(36 * S), y = (footer.Height - h) / 2;
            bReset.SetBounds(pad, y, bReset.Width, h);
            bClose.SetBounds(footer.Width - pad - bClose.Width, y, bClose.Width, h);
            bFile.SetBounds(bClose.Left - (int)(10 * S) - bFile.Width, y, bFile.Width, h);
        };
        AcceptButton = null; CancelButton = null;
        KeyPreview = true;
        KeyDown += (o, e) => { if (e.KeyCode == Keys.Escape && !Ui.RecordingHotkey) Close(); };

        // General
        cGeneral = AddCard("General", new[] { "Hotkey", "HideSystemCursorInParsec", "PointerScale" });
        hotkeyRow = new HotkeyRow(T, S, "Toggle hotkey", "Hotkey");
        hotkeyRow.Changed = v => Set("Hotkey", v);
        cGeneral.Add(hotkeyRow); rows.Add(hotkeyRow);
        Toggle(cGeneral, "Hide Windows pointer during Parsec", "HideSystemCursorInParsec");
        Slider(cGeneral, "Pointer size", "PointerScale", 0.5f, 4, 0.05f, "0.00", "×");
        // Glass
        cGlass = AddCard("Glass", new[] { "Glass", "GlassStrength", "GlassBevel", "GlassFrost", "GlassOutline", "GlassTint", "GlassTintAmount" });
        Toggle(cGlass, "Glass pointer", "Glass");
        Slider(cGlass, "Refraction", "GlassStrength", 0, 3, 0.05f, "0.00", "", "Glass");
        Slider(cGlass, "Bevel", "GlassBevel", 0.05f, 1, 0.01f, "0.00", "", "Glass");
        Slider(cGlass, "Frost", "GlassFrost", 0, 3, 0.05f, "0.00", "", "Glass");
        Slider(cGlass, "Outline", "GlassOutline", 0, 1, 0.01f, "0.00", "", "Glass");
        Colour(cGlass, "Tint colour", "GlassTint", "Glass");
        Slider(cGlass, "Tint amount", "GlassTintAmount", 0, 1, 0.01f, "0.00", "", "Glass");
        // Shadow
        cShadow = AddCard("Shadow", new[] { "Shadow", "ShadowOpacity", "ShadowBlur", "ShadowOffset" });
        Toggle(cShadow, "Drop shadow", "Shadow");
        Slider(cShadow, "Opacity", "ShadowOpacity", 0, 1, 0.01f, "0.00", "", "Shadow");
        Slider(cShadow, "Blur", "ShadowBlur", 0.5f, 12, 0.5f, "0.0", " px", "Shadow");
        Slider(cShadow, "Offset", "ShadowOffset", 0, 12, 0.5f, "0.0", " px", "Shadow");
        // Motion
        cMotion = AddCard("Motion", new[] { "Bend", "BendStrength" });
        Toggle(cMotion, "Jelly bend", "Bend");
        Slider(cMotion, "Bend strength", "BendStrength", 0, 3, 0.05f, "0.00", "", "Bend");
        // Pointy mode
        cPointy = AddCard("Pointy mode", new[] { "Pointy", "PointyTip", "PointyShapes", "PointyStiffness", "PointyWobble", "PointyAmount",
                                                 "PointyMaxAngle", "PointyMinSpeed", "PointySmoothing", "PointyReturn", "PointyReturnSeconds" });
        Toggle(cPointy, "Pointy mode (arrow follows its tip)", "Pointy");
        Choice(cPointy, "Leading end", "PointyTip", new[] { "tip", "tail" }, new[] { "Tip", "Tail" }, "Pointy");
        Choice(cPointy, "Apply to", "PointyShapes", new[] { "arrow", "arrow+hand" }, new[] { "Arrow", "Arrow + hand" }, "Pointy");
        Slider(cPointy, "Swing speed", "PointyStiffness", 0.2f, 3, 0.05f, "0.00", "×", "Pointy");
        Slider(cPointy, "Wobble", "PointyWobble", 0, 1, 0.01f, "0.00", "", "Pointy");
        Slider(cPointy, "Follow amount", "PointyAmount", 0, 1, 0.01f, "0.00", "", "Pointy");
        Slider(cPointy, "Max turn", "PointyMaxAngle", 0, 180, 5, "0", "°", "Pointy");
        Slider(cPointy, "Min speed", "PointyMinSpeed", 0, 1000, 10, "0", " px/s", "Pointy");
        Slider(cPointy, "Smoothing", "PointySmoothing", 0, 1, 0.01f, "0.00", "", "Pointy");
        Toggle(cPointy, "Return to upright when stopped", "PointyReturn", "Pointy");
        Slider(cPointy, "Return delay", "PointyReturnSeconds", 0, 5, 0.05f, "0.00", " s", "Pointy+PointyReturn");
        // Drips
        cDrips = AddCard("Drips", new[] { "Drips", "DripColor", "DripOpacity", "DripRate", "DripSize", "IdleDripSeconds", "MaxDrips" });
        Toggle(cDrips, "Liquid drips", "Drips");
        Colour(cDrips, "Colour", "DripColor", "Drips");
        Slider(cDrips, "Opacity", "DripOpacity", 0.05f, 1, 0.01f, "0.00", "", "Drips");
        Slider(cDrips, "Rate", "DripRate", 0, 10, 0.1f, "0.0", " /s", "Drips");
        Slider(cDrips, "Size", "DripSize", 0.3f, 4, 0.05f, "0.00", "×", "Drips");
        Slider(cDrips, "Keep dripping", "IdleDripSeconds", 0, 30, 0.5f, "0.0", " s", "Drips");
        Slider(cDrips, "Max drips", "MaxDrips", 0, 40, 1, "0", "", "Drips");
        // Preview
        cPreview = new Card(T, S, "Preview", null);
        preview = new PreviewPanel(T, S) { Height = (int)(210 * S) };
        cPreview.Add(preview);
        var anim = new ToggleRow(T, S, "Animate (move in a loop)", null) { Value = true };
        anim.Changed = v => preview.Animate = v;
        cPreview.Add(anim);
        scroll.Controls.Add(cPreview); cards.Add(cPreview);

        RefreshAll();
        scroll.Resize += (o, e) => LayoutCards();
        LayoutCards();

        flushTimer = new System.Windows.Forms.Timer { Interval = 100 };
        flushTimer.Tick += (o, e) => Flush();
        flushTimer.Start();
        watchTimer = new System.Windows.Forms.Timer { Interval = 600 };
        watchTimer.Tick += (o, e) => Watch();
        watchTimer.Start();
        FormClosing += (o, e) => { Flush(); flushTimer.Stop(); watchTimer.Stop(); preview.Stop(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = T.Dark ? 1 : 0;
        Ui.DwmSetWindowAttribute(Handle, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref on, 4);
        if (T.Dark) Ui.SetWindowTheme(scroll.Handle, "DarkMode_Explorer", null);
    }

    Card AddCard(string title, string[] keys)
    {
        var c = new Card(T, S, title, () => ResetKeys(keys));
        scroll.Controls.Add(c); cards.Add(c);
        return c;
    }
    void Toggle(Card c, string label, string key, string dep = null)
    {
        var r = new ToggleRow(T, S, label, key);
        r.Changed = v => Set(key, v);
        Track(c, r, dep);
    }
    void Slider(Card c, string label, string key, float min, float max, float step, string fmt, string suffix, string dep = null)
    {
        var r = new SliderRow(T, S, label, key) { Min = min, Max = max, Step = step, Fmt = fmt, Suffix = suffix };
        bool isInt = typeof(Config).GetField(key).FieldType == typeof(int);
        r.Changed = v => { if (isInt) Set(key, (int)Math.Round(v)); else Set(key, v); };
        Track(c, r, dep);
    }
    void Choice(Card c, string label, string key, string[] values, string[] labels, string dep = null)
    {
        var r = new ChoiceRow(T, S, label, key) { Values = values, Labels = labels };
        r.Changed = v => Set(key, v);
        Track(c, r, dep);
    }
    void Colour(Card c, string label, string key, string dep = null)
    {
        var r = new ColorRow(T, S, label, key);
        r.Changed = v => Set(key, v);
        Track(c, r, dep);
    }
    void Track(Card c, Row r, string dep)
    {
        c.Add(r); rows.Add(r);
        if (dep != null)
        {
            string[] deps = dep.Split('+');
            enabledWhen[r.Key] = () => { foreach (var d in deps) if (!(bool)Get(d)) return false; return true; };
        }
    }

    object Get(string key) { return typeof(Config).GetField(key).GetValue(work); }

    void Set(string key, object value)
    {
        typeof(Config).GetField(key).SetValue(work, value);
        pending[key] = IniFile.Format(value);
        UpdateEnabled();
        preview.SetConfig(work);
        if (key == "Hotkey") hotkeyRow.Note = Ui.HotkeyConflict((string)value);
    }

    string[] AllKeys()
    {
        var l = new List<string>();
        foreach (var r in rows) if (r.Key != null) l.Add(r.Key);
        return l.ToArray();
    }

    void ResetKeys(string[] keys)
    {
        var d = new Config();
        foreach (var k in keys) { object v = typeof(Config).GetField(k).GetValue(d); typeof(Config).GetField(k).SetValue(work, v); pending[k] = IniFile.Format(v); }
        RefreshAll();
    }

    void RefreshAll()
    {
        foreach (var r in rows) if (r.Key != null) r.Load(Get(r.Key));
        hotkeyRow.Note = Ui.HotkeyConflict(work.Hotkey);
        UpdateEnabled();
        preview.SetConfig(work);
    }

    void UpdateEnabled()
    {
        foreach (var r in rows)
        {
            Func<bool> f;
            bool en = r.Key == null || !enabledWhen.TryGetValue(r.Key, out f) || f();
            if (r.Enabled != en) r.Enabled = en;
        }
    }

    void Flush()
    {
        if (pending.Count == 0) return;
        IniFile.Set(Ui.IniPath, new Dictionary<string, string>(pending));
        pending.Clear();
        try { knownStamp = File.GetLastWriteTimeUtc(Ui.IniPath); } catch { }
    }

    // pick up edits made by hand in the ini (or from the tray menu) while the window is open
    void Watch()
    {
        string st = Tray.StatusText().Replace("BlobbyMouse – ", "");
        if (st != status) { status = st; header.Invalidate(); }
        if (pending.Count > 0) return;
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(Ui.IniPath); } catch { return; }
        if (stamp == knownStamp) { if (hotkeyRow != null) hotkeyRow.Note = Ui.HotkeyConflict(work.Hotkey); return; }
        knownStamp = stamp;
        work = Config.FromFile(Ui.IniPath);
        RefreshAll();
    }

    public string Status { get { return status; } }

    void LayoutCards()
    {
        int W = scroll.ClientSize.Width, gap = (int)(16 * S), pad = (int)(20 * S);
        int cols = W >= 1000 * S ? 3 : W >= 660 * S ? 2 : 1;
        Card[][] plan = cols == 3 ? new[] { new[] { cGeneral, cGlass, cMotion }, new[] { cShadow, cPointy }, new[] { cPreview, cDrips } }
                      : cols == 2 ? new[] { new[] { cPreview, cPointy, cMotion }, new[] { cGeneral, cGlass, cShadow, cDrips } }
                      : new[] { new[] { cPreview, cGeneral, cGlass, cShadow, cMotion, cPointy, cDrips } };
        int colW = (W - 2 * pad - (cols - 1) * gap) / cols;
        int sx = scroll.AutoScrollPosition.X, sy = scroll.AutoScrollPosition.Y;
        scroll.SuspendLayout();
        for (int c = 0; c < cols; c++)
        {
            int y = (int)(4 * S);
            foreach (var card in plan[c])
            {
                int h = card.Arrange(colW);
                card.SetBounds(pad + c * (colW + gap) + sx, y + sy, colW, h);
                y += h + gap;
            }
        }
        scroll.ResumeLayout();
    }

    class HeaderPanel : Panel
    {
        readonly SettingsForm f;
        public HeaderPanel(SettingsForm form) { f = form; DoubleBuffered = true; ResizeRedraw = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; float S = f.S; var T = f.T;
            g.Clear(T.Bg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pad = (int)(20 * S), icon = (int)(36 * S);
            using (var bmp = Ui.DrawLogo(icon)) g.DrawImage(bmp, pad, (Height - icon) / 2);
            using (var big = Ui.F(22, S, true)) TextRenderer.DrawText(g, "BlobbyMouse", big, new Point(pad + icon + (int)(12 * S), (int)(12 * S)), T.Text, TextFormatFlags.NoPadding);
            using (var small = Ui.F(13, S)) TextRenderer.DrawText(g, "Glass pointer settings · changes apply instantly · v" + Ui.Version, small,
                new Point(pad + icon + (int)(13 * S), (int)(44 * S)), T.Sub, TextFormatFlags.NoPadding);
            // status chip
            using (var font = Ui.F(13, S))
            {
                string s = f.Status;
                var sz = TextRenderer.MeasureText(g, s, font, Size.Empty, TextFormatFlags.NoPadding);
                var r = new RectangleF(Width - pad - sz.Width - 34 * S, (Height - 30 * S) / 2, sz.Width + 34 * S, 30 * S);
                using (var p = Theme.Round(r, 15 * S)) using (var b = new SolidBrush(T.Card)) using (var pen = new Pen(T.Border)) { g.FillPath(b, p); g.DrawPath(pen, p); }
                bool on = BlobbyMouse.manualOn || BlobbyMouse.parsecActive;
                using (var dot = new SolidBrush(on ? Color.FromArgb(255, 16, 185, 96) : T.Sub)) g.FillEllipse(dot, r.X + 12 * S, r.Y + r.Height / 2 - 4 * S, 8 * S, 8 * S);
                TextRenderer.DrawText(g, s, font, new Point((int)(r.X + 26 * S), (int)(r.Y + (r.Height - sz.Height) / 2)), T.Text, TextFormatFlags.NoPadding);
            }
        }
    }
}

// ---- controls ---------------------------------------------------------------------------------------
class Card : Control
{
    readonly Theme T; readonly float S; readonly string title; readonly Action reset;
    readonly List<Control> items = new List<Control>();
    Rectangle resetRect; bool hoverReset;

    public Card(Theme t, float s, string title, Action reset)
    {
        T = t; S = s; this.title = title; this.reset = reset;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = t.Bg;
    }
    public void Add(Control c) { items.Add(c); Controls.Add(c); }

    // lays out the rows for this width; returns the card height
    public int Arrange(int width)
    {
        int pad = (int)(16 * S), y = (int)(50 * S);
        foreach (var c in items)
        {
            int h = c is Row ? ((Row)c).PreferredHeight : c.Height;
            c.SetBounds(pad, y, width - 2 * pad, h);
            y += h;
        }
        return y + (int)(12 * S);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(T.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var p = Theme.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 8 * S))
        using (var b = new SolidBrush(T.Card)) using (var pen = new Pen(T.Border)) { g.FillPath(b, p); g.DrawPath(pen, p); }
        int pad = (int)(16 * S);
        using (var f = Ui.F(15, S, true)) TextRenderer.DrawText(g, title, f, new Point(pad, (int)(16 * S)), T.Text, TextFormatFlags.NoPadding);
        if (reset != null)
            using (var f = Ui.F(13, S))
            {
                var sz = TextRenderer.MeasureText(g, "Reset", f, Size.Empty, TextFormatFlags.NoPadding);
                resetRect = new Rectangle(Width - pad - sz.Width, (int)(17 * S), sz.Width, sz.Height);
                TextRenderer.DrawText(g, "Reset", f, resetRect.Location, hoverReset ? T.Text : T.Accent, TextFormatFlags.NoPadding);
            }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool h = reset != null && resetRect.Contains(e.Location);
        if (h != hoverReset) { hoverReset = h; Cursor = h ? Cursors.Hand : Cursors.Default; Invalidate(resetRect); }
    }
    protected override void OnMouseLeave(EventArgs e) { if (hoverReset) { hoverReset = false; Invalidate(); } }
    protected override void OnMouseClick(MouseEventArgs e) { if (reset != null && resetRect.Contains(e.Location)) reset(); }
}

abstract class Row : Control
{
    protected readonly Theme T; protected readonly float S;
    public readonly string Label, Key;
    protected bool hover;
    protected Row(Theme t, float s, string label, string key)
    {
        T = t; S = s; Label = label; Key = key;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        BackColor = t.Card; Font = Ui.F(14, s); TabStop = true;
    }
    public virtual int PreferredHeight { get { return (int)(40 * S); } }
    public abstract void Load(object v);
    protected Color Fore { get { return Enabled ? T.Text : T.Disabled; } }
    protected void DrawLabel(Graphics g, int width)
    {
        TextRenderer.DrawText(g, Label, Font, new Rectangle(0, 0, width, Height), Fore,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected void FocusRing(Graphics g, RectangleF r, float rad)
    {
        if (!Focused || !ShowFocusCues) return;
        r.Inflate(3 * S, 3 * S);
        using (var p = Theme.Round(r, rad + 3 * S)) using (var pen = new Pen(T.Text, 1.6f * S)) g.DrawPath(pen, p);
    }
}

class SliderRow : Row
{
    public float Min, Max = 1, Step = 0.01f, Value; public string Fmt = "0.00", Suffix = "";
    public Action<float> Changed;
    bool drag;
    public SliderRow(Theme t, float s, string label, string key) : base(t, s, label, key) { }
    public override void Load(object v) { Value = Convert.ToSingle(v, CultureInfo.InvariantCulture); Invalidate(); }
    int LabelW { get { return (int)Math.Min(150 * S, Width * 0.42f); } }
    int ValueW { get { return (int)(58 * S); } }
    RectangleF TrackRect { get { float x0 = LabelW + 10 * S, x1 = Width - ValueW - 12 * S; return new RectangleF(x0, Height / 2f - 2 * S, Math.Max(10, x1 - x0), 4 * S); } }
    float Frac { get { return Math.Max(0, Math.Min(1, (Value - Min) / (Max - Min))); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        DrawLabel(g, LabelW);
        var tr = TrackRect; float tx = tr.X + tr.Width * Frac;
        using (var p = Theme.Round(tr, 2 * S)) using (var b = new SolidBrush(Enabled ? T.Track : T.Border)) g.FillPath(b, p);
        if (tx > tr.X + 1)
            using (var p = Theme.Round(new RectangleF(tr.X, tr.Y, tx - tr.X, tr.Height), 2 * S)) using (var b = new SolidBrush(Enabled ? T.Accent : T.Disabled)) g.FillPath(b, p);
        float R = 10 * S, inner = (drag ? 4.5f : hover ? 7f : 5.5f) * S;
        var thumb = new RectangleF(tx - R, Height / 2f - R, 2 * R, 2 * R);
        using (var b = new SolidBrush(T.Thumb)) g.FillEllipse(b, thumb);
        using (var pen = new Pen(T.Border, 1f)) g.DrawEllipse(pen, thumb);
        using (var b = new SolidBrush(Enabled ? T.Accent : T.Disabled)) g.FillEllipse(b, tx - inner, Height / 2f - inner, 2 * inner, 2 * inner);
        FocusRing(g, thumb, R);
        string txt = Value.ToString(Fmt, CultureInfo.InvariantCulture) + Suffix;
        TextRenderer.DrawText(g, txt, Font, new Rectangle(Width - ValueW, 0, ValueW, Height), Enabled ? T.Sub : T.Disabled,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
    }

    void SetFromX(int x)
    {
        var tr = TrackRect;
        Set(Min + (x - tr.X) / tr.Width * (Max - Min));
    }
    void Set(float v)
    {
        v = Math.Max(Min, Math.Min(Max, v));
        v = (float)Math.Round(Math.Round((v - Min) / Step) * Step + Min, 4);
        if (Math.Abs(v - Value) < 1e-6f) return;
        Value = v; Invalidate();
        if (Changed != null) Changed(v);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || e.X < LabelW) { base.OnMouseDown(e); return; }
        Focus(); drag = true; Capture = true; SetFromX(e.X); Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e) { if (drag) SetFromX(e.X); base.OnMouseMove(e); }
    protected override void OnMouseUp(MouseEventArgs e) { if (drag) { drag = false; Capture = false; Invalidate(); } base.OnMouseUp(e); }
    protected override void OnMouseWheel(MouseEventArgs e) { if (Focused) Set(Value + Math.Sign(e.Delta) * Step); else base.OnMouseWheel(e); }
    protected override bool IsInputKey(Keys k) { var c = k & Keys.KeyCode; return c == Keys.Left || c == Keys.Right || c == Keys.Up || c == Keys.Down || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Left: case Keys.Down: Set(Value - Step); break;
            case Keys.Right: case Keys.Up: Set(Value + Step); break;
            case Keys.PageDown: Set(Value - 10 * Step); break;
            case Keys.PageUp: Set(Value + 10 * Step); break;
            case Keys.Home: Set(Min); break;
            case Keys.End: Set(Max); break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;
    }
}

class ToggleRow : Row
{
    public bool Value; public Action<bool> Changed;
    public ToggleRow(Theme t, float s, string label, string key) : base(t, s, label, key) { }
    public override void Load(object v) { Value = (bool)v; Invalidate(); }
    RectangleF Switch { get { float w = 40 * S, h = 20 * S; return new RectangleF(Width - w - 2 * S, (Height - h) / 2, w, h); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        var sw = Switch;
        DrawLabel(g, (int)(sw.X - 10 * S));
        using (var p = Theme.Round(sw, sw.Height / 2))
        {
            if (Value) using (var b = new SolidBrush(Enabled ? T.Accent : T.Disabled)) g.FillPath(b, p);
            else
            {
                if (hover && Enabled) using (var b = new SolidBrush(T.Hover)) g.FillPath(b, p);
                using (var pen = new Pen(Enabled ? T.Sub : T.Disabled, 1.2f * S)) g.DrawPath(pen, p);
            }
        }
        float k = (hover && Enabled ? 7f : 6f) * S, cx = Value ? sw.Right - sw.Height / 2 : sw.X + sw.Height / 2, cy = sw.Y + sw.Height / 2;
        using (var b = new SolidBrush(Value ? T.OnAccent : (Enabled ? T.Sub : T.Disabled))) g.FillEllipse(b, cx - k, cy - k, 2 * k, 2 * k);
        FocusRing(g, sw, sw.Height / 2);
    }
    void Flip() { Value = !Value; Invalidate(); if (Changed != null) Changed(Value); }
    protected override void OnMouseClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Focus(); Flip(); } base.OnMouseClick(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { Flip(); e.Handled = true; } else base.OnKeyDown(e); }
}

// Two or three mutually exclusive options as a segmented button (stored as a string value).
class ChoiceRow : Row
{
    public string[] Values, Labels; public string Value = ""; public Action<string> Changed;
    public ChoiceRow(Theme t, float s, string label, string key) : base(t, s, label, key) { }
    public override void Load(object v) { Value = Convert.ToString(v, CultureInfo.InvariantCulture); Invalidate(); }
    RectangleF Box { get { float w = Math.Min(Width * 0.58f, 96 * S * Values.Length), h = 28 * S; return new RectangleF(Width - w - 1, (Height - h) / 2, w, h); } }
    int Index { get { return Math.Max(0, Array.IndexOf(Values, Value)); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        var bx = Box; DrawLabel(g, (int)(bx.X - 10 * S));
        using (var p = Theme.Round(bx, 6 * S)) using (var pen = new Pen(Enabled ? T.Border : T.Disabled, 1.2f * S)) g.DrawPath(pen, p);
        float sw = bx.Width / Values.Length;
        for (int i = 0; i < Values.Length; i++)
        {
            var r = new RectangleF(bx.X + i * sw, bx.Y, sw, bx.Height);
            bool sel = i == Index;
            if (sel) { var ri = r; ri.Inflate(-2 * S, -2 * S); using (var p = Theme.Round(ri, 4 * S)) using (var b = new SolidBrush(Enabled ? T.Accent : T.Disabled)) g.FillPath(b, p); }
            TextRenderer.DrawText(g, Labels[i], Font, Rectangle.Round(r), sel ? (Enabled ? T.OnAccent : T.Card) : Fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
        FocusRing(g, bx, 6 * S);
    }
    void Pick(int i) { i = Math.Max(0, Math.Min(Values.Length - 1, i)); if (Values[i] == Value) return; Value = Values[i]; Invalidate(); if (Changed != null) Changed(Value); }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        var bx = Box;
        if (e.Button == MouseButtons.Left && bx.Contains(e.Location)) { Focus(); Pick((int)((e.X - bx.X) / (bx.Width / Values.Length))); }
        base.OnMouseClick(e);
    }
    protected override bool IsInputKey(Keys k) { var c = k & Keys.KeyCode; return c == Keys.Left || c == Keys.Right || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Left) Pick(Index - 1);
        else if (e.KeyCode == Keys.Right) Pick(Index + 1);
        else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) Pick((Index + 1) % Values.Length);
        else { base.OnKeyDown(e); return; }
        e.Handled = true;
    }
}

class ColorRow : Row
{
    public Color Value; public Action<Color> Changed;
    public ColorRow(Theme t, float s, string label, string key) : base(t, s, label, key) { Cursor = Cursors.Hand; }
    public override void Load(object v) { Value = (Color)v; Invalidate(); }
    RectangleF Swatch { get { float w = 46 * S, h = 24 * S; return new RectangleF(Width - w - 2 * S, (Height - h) / 2, w, h); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        var sw = Swatch;
        DrawLabel(g, (int)(sw.X - 90 * S));
        string hex = IniFile.Format(Value);
        TextRenderer.DrawText(g, hex, Font, new Rectangle((int)(sw.X - 90 * S), 0, (int)(80 * S), Height), Enabled ? T.Sub : T.Disabled,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
        using (var p = Theme.Round(sw, 5 * S))
        {
            using (var b = new SolidBrush(Enabled ? Value : Color.FromArgb(90, Value))) g.FillPath(b, p);
            using (var pen = new Pen(hover && Enabled ? T.Text : T.Border, 1.2f * S)) g.DrawPath(pen, p);
        }
        FocusRing(g, sw, 5 * S);
    }
    void Pick()
    {
        using (var d = new ColorDialog { Color = Value, FullOpen = true, AnyColor = true })
            if (d.ShowDialog(FindForm()) == DialogResult.OK)
            {
                Value = Color.FromArgb(255, d.Color); Invalidate();
                if (Changed != null) Changed(Value);
            }
    }
    protected override void OnMouseClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Pick(); base.OnMouseClick(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { Pick(); e.Handled = true; } else base.OnKeyDown(e); }
}

// Click, then press a shortcut. A low-level keyboard hook catches it even if another app has
// registered the combination (so it can be recorded and overridden); Esc cancels.
class HotkeyRow : Row
{
    public string Value = ""; public Action<string> Changed;
    string note, hint; bool recording;
    IntPtr hook; LLProc hookRef;
    delegate IntPtr LLProc(int code, IntPtr w, IntPtr l);
    public HotkeyRow(Theme t, float s, string label, string key) : base(t, s, label, key) { Cursor = Cursors.Hand; }
    public override int PreferredHeight { get { return (int)(76 * S); } }
    public override void Load(object v) { Value = (string)v; Invalidate(); }
    public string Note { get { return note; } set { if (value != note) { note = value; Invalidate(); } } }
    RectangleF Box { get { float w = Math.Min(190 * S, Width * 0.55f), h = 32 * S; return new RectangleF(Width - w - 2 * S, 4 * S, w, h); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        var box = Box;
        TextRenderer.DrawText(g, Label, Font, new Rectangle(0, (int)box.Y, (int)(box.X - 8 * S), (int)box.Height), Fore,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        using (var p = Theme.Round(box, 5 * S))
        {
            using (var b = new SolidBrush(recording ? T.Hover : (T.Dark ? Color.FromArgb(50, 50, 50) : Color.FromArgb(250, 250, 250)))) g.FillPath(b, p);
            using (var pen = new Pen(recording ? T.Accent : (hover ? T.Sub : T.Border), (recording ? 2f : 1.2f) * S)) g.DrawPath(pen, p);
        }
        string txt = recording ? (hint ?? "Press a shortcut… (Esc cancels)") : Value;
        TextRenderer.DrawText(g, txt, Font, Rectangle.Round(box), recording ? T.Sub : T.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
        FocusRing(g, box, 5 * S);
        string n = recording ? "Needs at least one of Ctrl, Alt, Shift or Win." : (note ?? "Click the box to record a new shortcut.");
        using (var f = Ui.F(12, S))
            TextRenderer.DrawText(g, n, f, new Rectangle(0, (int)(box.Bottom + 4 * S), Width, Height - (int)(box.Bottom + 4 * S)),
                note != null && !recording ? T.Warn : T.Sub, TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
    }

    protected override void OnMouseClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Focus(); StartRecording(); } base.OnMouseClick(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (!recording && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)) { StartRecording(); e.Handled = true; } else base.OnKeyDown(e); }
    protected override void OnLostFocus(EventArgs e) { StopRecording(); base.OnLostFocus(e); }
    protected override void Dispose(bool disposing) { StopRecording(); base.Dispose(disposing); }

    void StartRecording()
    {
        if (recording) return;
        recording = true; hint = null; Ui.RecordingHotkey = true;
        hookRef = HookProc;
        hook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, hookRef, GetModuleHandle(null), 0);
        Invalidate();
    }
    void StopRecording()
    {
        if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        if (recording) { recording = false; Ui.RecordingHotkey = false; Invalidate(); }
    }
    static bool IsModifier(int vk) { return vk == 0x10 || vk == 0x11 || vk == 0x12 || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C; }
    static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    IntPtr HookProc(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && recording)
        {
            int vk = Marshal.ReadInt32(l), msg = w.ToInt32();
            bool down = msg == 0x100 || msg == 0x104;
            if (!IsModifier(vk))
            {
                if (down)
                {
                    int mods = (Down(0x11) ? 2 : 0) | (Down(0x12) ? 1 : 0) | (Down(0x10) ? 4 : 0) | (Down(0x5B) || Down(0x5C) ? 8 : 0);
                    if (vk == 0x1B && mods == 0) { BeginInvoke((MethodInvoker)StopRecording); return new IntPtr(1); }
                    if (mods == 0) { hint = Ui.FormatHotkey(0, vk) + " needs a modifier"; Invalidate(); return new IntPtr(1); }
                    string hk = Ui.FormatHotkey(mods, vk);
                    BeginInvoke((MethodInvoker)delegate
                    {
                        StopRecording();
                        Value = hk; Invalidate();
                        if (Changed != null) Changed(hk);
                    });
                }
                return new IntPtr(1);   // swallow the key itself (modifiers pass through)
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, w, l);
    }

    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, LLProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string n);
}

class FlatButton : Control
{
    readonly Theme T; readonly float S; readonly bool primary; bool hover, down;
    public FlatButton(Theme t, float s, string text, bool primary)
    {
        T = t; S = s; Text = text; this.primary = primary;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Font = Ui.F(14, s); BackColor = t.Bg; Cursor = Cursors.Hand; TabStop = true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        Color fill = primary ? T.Accent : (T.Dark ? Color.FromArgb(55, 55, 55) : Color.White);
        if (hover) fill = primary ? ControlPaint.Light(T.Accent, 0.15f) : T.Hover;
        if (down) fill = primary ? ControlPaint.Dark(T.Accent, 0.05f) : T.Border;
        using (var p = Theme.Round(r, 5 * S))
        {
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            if (!primary) using (var pen = new Pen(T.Border)) g.DrawPath(pen, p);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, primary ? T.OnAccent : T.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        if (Focused && ShowFocusCues) { r.Inflate(-3 * S, -3 * S); using (var p = Theme.Round(r, 3 * S)) using (var pen = new Pen(primary ? T.OnAccent : T.Text, 1f)) g.DrawPath(pen, p); }
    }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { OnClick(EventArgs.Empty); e.Handled = true; } else base.OnKeyDown(e); }
}

// Draws the pointer exactly as the overlay does (same Renderer), over a sample background, moving in
// a loop (curves, sharp corners, a wiggle) with a pause so bend, Pointy mode and the still glass are all visible.
class PreviewPanel : Control
{
    readonly Theme T; readonly float S;
    readonly Renderer R = new Renderer();
    Config cfg; bool reload = true;
    Bitmap bg, frameBmp; int[] bgPx;
    readonly System.Windows.Forms.Timer timer;
    readonly Stopwatch clock = Stopwatch.StartNew();
    double lastT; float px, py, vx, vy; bool havePos;
    public bool Animate = true;

    public PreviewPanel(Theme t, float s)
    {
        T = t; S = s;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = t.Card;
        timer = new System.Windows.Forms.Timer { Interval = 33 };
        timer.Tick += (o, e) => Invalidate();
        timer.Start();
    }
    public void Stop() { timer.Stop(); }
    public void SetConfig(Config c) { cfg = c.Clone(); reload = true; }

    void Reload()
    {
        reload = false;
        if (cfg == null) return;
        uint dpi = (uint)Math.Round(96 * S);
        int w, h, x, y; float cell;
        IntPtr arrow = LoadCursor(IntPtr.Zero, 32512), real;
        int[] spr = null;
        try { spr = BlobbyMouse.CursorPixels(SysCursors.Hidden && SysCursors.Cache.TryGetValue(arrow, out real) ? real : arrow, out w, out h, out x, out y); }
        catch { w = h = x = y = 0; }
        if (spr == null) { spr = BlobbyMouse.ArrowPixels(dpi, out w, out h, out x, out y); cell = 32 * S; } else cell = Math.Max(w, h);
        R.cfg = cfg;
        R.Load(spr, w, h, x, y, cfg.PointerScale * BlobbyMouse.RealPointerSize(dpi) / cell, S, cfg.PointerScale * BlobbyMouse.RealPointerSize(dpi) / 32f, true, true);
    }

    void MakeBackground()
    {
        int W = Math.Max(1, Width), H = Math.Max(1, Height);
        if (bg != null) bg.Dispose();
        bg = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bg))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int a = (int)(W * 0.38f), b = (int)(W * 0.68f), cs = Math.Max(4, (int)(16 * S));
            for (int y = 0; y < H; y += cs) for (int x = 0; x < a; x += cs)
                g.FillRectangle(((x / cs + y / cs) % 2 == 0) ? Brushes.Black : Brushes.White, x, y, Math.Min(cs, a - x), cs);
            var cols = new[] { Color.DeepSkyBlue, Color.MediumSeaGreen, Color.Gold, Color.Tomato, Color.MediumOrchid, Color.SteelBlue };
            int sw = Math.Max(3, (int)(12 * S));
            for (int x = a, i = 0; x < b; x += sw, i++) using (var br = new SolidBrush(cols[i % cols.Length])) g.FillRectangle(br, x, 0, Math.Min(sw, b - x), H);
            using (var br = new LinearGradientBrush(new Rectangle(b, 0, W - b, H), Color.FromArgb(255, 255, 120, 60), Color.FromArgb(255, 110, 60, 200), 60f))
                g.FillRectangle(br, b, 0, W - b, H);
            using (var f = new Font("Segoe UI", 64 * S, FontStyle.Bold, GraphicsUnit.Pixel))
                TextRenderer.DrawText(g, "Aa", f, new Rectangle(b, 0, W - b, H), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        var data = bg.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        bgPx = new int[W * H];
        Marshal.Copy(data.Scan0, bgPx, 0, W * H);
        bg.UnlockBits(data);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); bg = null; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (bg == null || bg.Width != Width || bg.Height != Height) MakeBackground();
        if (reload) Reload();
        // rounded clip so the sample sits inside the card nicely
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var clip = Theme.Round(new RectangleF(0, 0, Width, Height), 6 * S))
        {
            g.SetClip(clip);
            g.DrawImageUnscaled(bg, 0, 0);
            if (cfg != null && R.frame != null) DrawPointer(g);
            g.ResetClip();
        }
    }

    void DrawPointer(Graphics g)
    {
        double t = clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(Math.Max(t - lastT, 0.001), 0.05); lastT = t;
        float cx = Width * 0.5f, cy = Height * 0.48f, rx = Width * 0.32f, ry = Height * 0.27f, nx, ny;
        if (Animate)
        {
            float ux, uy; LoopPos(t % Loop, out ux, out uy);
            nx = cx + rx * ux; ny = cy + ry * uy;
        }
        else { nx = cx - rx * 0.2f; ny = cy - ry * 0.3f; }
        if (havePos)
        {
            float k = 1 - (float)Math.Exp(-dt / 0.03);
            vx += ((nx - px) / dt - vx) * k; vy += ((ny - py) / dt - vy) * k;
        }
        px = nx; py = ny; havePos = true;
        float speed = (float)Math.Sqrt(vx * vx + vy * vy);
        R.Step(dt, t, vx, vy, speed);
        int wx = (int)Math.Round(px) - R.hx - R.margin, wy = (int)Math.Round(py) - R.hy - R.margin;
        R.cap = bgPx; R.capX = 0; R.capY = 0; R.capW = bg.Width; R.capH = bg.Height;
        R.Render(wx, wy, true);
        if (frameBmp == null || frameBmp.Width != R.W || frameBmp.Height != R.H)
        {
            if (frameBmp != null) frameBmp.Dispose();
            frameBmp = new Bitmap(R.W, R.H, PixelFormat.Format32bppPArgb);
        }
        var data = frameBmp.LockBits(new Rectangle(0, 0, R.W, R.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        Marshal.Copy(R.frame, 0, data.Scan0, R.frame.Length);
        frameBmp.UnlockBits(data);
        g.DrawImageUnscaled(frameBmp, wx, wy);
    }

    // The loop: a smooth circle (2 s), a zig-zag with sharp corners (1.5 s; stiffness and wobble show at
    // each corner), a wiggly sweep (2 s; smoothing and the minimum speed show), then a pause (2.5 s;
    // the return to upright). Unit coordinates; it starts and ends at (1, 0).
    public const double Loop = 8;
    public static void LoopPos(double u, out float x, out float y)
    {
        if (u < 2) { double a = Math.PI * u; x = (float)Math.Cos(a); y = (float)Math.Sin(a); return; }
        if (u < 3.5)
        {
            float[] px = { 1, 0.1f, -0.3f, -1 }, py = { 0, -0.95f, 0.95f, 0 };
            double s = (u - 2) / 0.5; int i = Math.Min(2, (int)s); float f = (float)(s - i);
            x = px[i] + (px[i + 1] - px[i]) * f; y = py[i] + (py[i + 1] - py[i]) * f; return;
        }
        if (u < 5.5) { double s = (u - 3.5) / 2; x = (float)(-1 + 2 * s); y = (float)(0.4 * Math.Sin(2 * Math.PI * 4 * s)); return; }
        x = 1; y = 0;
    }

    protected override void Dispose(bool disposing) { if (disposing) { timer.Dispose(); if (bg != null) bg.Dispose(); if (frameBmp != null) frameBmp.Dispose(); } base.Dispose(disposing); }
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr h, int id);
}
