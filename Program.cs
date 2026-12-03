using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace VcpSwitch;

static class Program
{
    public const string AppName = "VcpSwitch";
    public static readonly string ConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");
    public static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "log.txt");

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0) return RunCommandLine(args);

        using var mutex = new Mutex(true, @"Local\" + AppName, out bool firstInstance);
        if (!firstInstance) return 0; // already running: its hotkeys are registered

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
        return 0;
    }

    /// <summary>--list and --set run without the tray, print to the calling console and exit.</summary>
    static int RunCommandLine(string[] args)
    {
        AttachConsole(-1); // WinExe has no console of its own; borrow the parent's
        Console.WriteLine();

        if (args[0] == "--list")
        {
            var monitors = DdcMonitor.GetAll();
            if (monitors.Count == 0) Console.WriteLine("No physical monitors found.");
            foreach (var m in monitors)
            {
                string input = m.TryGetVcp(DdcMonitor.InputSource, out uint cur, out _)
                    ? $"{cur & 0xFF} (raw 0x{cur:X4})"
                    : "no DDC/CI reply";
                Console.WriteLine($"#{m.Index}  \"{m.Description}\"  VCP 0x60 = {input}");
                m.Dispose();
            }
            return 0;
        }

        if (args[0] == "--set" && args.Length > 1 && uint.TryParse(args[1], out uint value))
        {
            Config config;
            try { config = Config.Load(); }
            catch (Exception ex) { return Fail($"Could not read config.json: {ex.Message}"); }

            using var mon = DdcMonitor.Find(config.MonitorMatch, msg => { Log.Write(msg); Console.WriteLine(msg); });
            if (mon == null) return Fail($"Monitor not found: nothing matches \"{config.MonitorMatch}\" and no monitor answered DDC/CI.");
            if (!mon.TrySetVcp(config.VcpCodeByte, value))
                return Fail($"DDC/CI write failed: VCP 0x{config.VcpCodeByte:X2} = {value} on \"{mon.Description}\".");
            Console.WriteLine($"Set VCP 0x{config.VcpCodeByte:X2} = {value} on \"{mon.Description}\".");
            return 0;
        }

        Console.WriteLine("Usage: VcpSwitch.exe [--list | --set <value>]");
        return 2;

        static int Fail(string msg) { Log.Write("ERROR " + msg); Console.Error.WriteLine(msg); return 1; }
    }

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);
}

// ---- Configuration --------------------------------------------------------------------------

sealed class Shortcut
{
    public string Hotkey { get; set; } = "";
    public uint Value { get; set; }
    public string Label { get; set; } = "";
}

sealed class Config
{
    public string MonitorMatch { get; set; } = "AOC";
    /// <summary>Hex ("0x60") or decimal ("96").</summary>
    public string VcpCode { get; set; } = "0x60";
    public List<Shortcut> Shortcuts { get; set; } =
    [
        new() { Hotkey = "ScrollLock, ScrollLock", Value = 17, Label = "USB-C Screen" },
    ];

    [JsonIgnore]
    public byte VcpCodeByte => VcpCode.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? byte.Parse(VcpCode[2..], NumberStyles.HexNumber)
        : byte.Parse(VcpCode);

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // write "Ctrl+Alt+1", not "Ctrl+Alt+1"
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads config.json, creating it with defaults on first run. Throws if it is invalid.</summary>
    public static Config Load()
    {
        if (!File.Exists(Program.ConfigPath))
        {
            var defaults = new Config();
            File.WriteAllText(Program.ConfigPath, JsonSerializer.Serialize(defaults, Json));
            return defaults;
        }
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Program.ConfigPath), Json)
                     ?? throw new InvalidDataException("config.json is empty.");
        _ = config.VcpCodeByte; // fail now, not on the first hotkey press
        return config;
    }
}

static class Log
{
    public static void Write(string message)
    {
        try { File.AppendAllText(Program.LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}"); }
        catch { /* a log we cannot write must not crash the app */ }
    }
}

// ---- Tray -----------------------------------------------------------------------------------

sealed class TrayApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly NotifyIcon _tray = new() { Icon = MakeIcon(), Text = "VCP input switcher", Visible = true };
    const int DoubleTapMs = 500;

    readonly HotkeyWindow _hotkeys = new();
    readonly List<HotkeyGroup> _groups = []; // index = hotkey id
    Config _config = new();

    /// <summary>All shortcuts that share one key combination. Pressing it cycles through them.</summary>
    sealed class HotkeyGroup(uint modifiers, uint vk, bool doubleTap)
    {
        public uint Modifiers = modifiers, Vk = vk;
        public bool DoubleTap = doubleTap;
        public List<Shortcut> Shortcuts = [];
        public long LastTap;
        public int LastUsed = -1;
    }

    public TrayApp()
    {
        _hotkeys.Pressed += OnHotkey;
        LoadConfig();
    }

    void OnHotkey(int id)
    {
        if (id >= _groups.Count) return;
        var g = _groups[id];
        if (g.DoubleTap)
        {
            long now = Environment.TickCount64;
            if (now - g.LastTap > DoubleTapMs) { g.LastTap = now; return; } // first tap: wait for the second
            g.LastTap = 0;
        }
        if (g.Shortcuts.Count == 1) Switch(g.Shortcuts[0]);
        else SwitchNext(g);
    }

    /// <summary>Switches to the shortcut after the current input in the group (toggle for two).</summary>
    void SwitchNext(HotkeyGroup g)
    {
        using var mon = FindMonitor();
        if (mon == null) return;
        int current = -1;
        if (_config.VcpCodeByte == DdcMonitor.InputSource && mon.TryGetVcp(DdcMonitor.InputSource, out uint raw, out _))
            current = g.Shortcuts.FindIndex(s => s.Value == (raw & 0xFF));
        if (current < 0) current = g.LastUsed;
        int next = (current + 1) % g.Shortcuts.Count;
        if (Switch(mon, g.Shortcuts[next])) g.LastUsed = next;
    }

    void LoadConfig()
    {
        var errors = new List<string>();
        try { _config = Config.Load(); }
        catch (Exception ex) { errors.Add($"Could not read config.json: {ex.Message}"); }

        _hotkeys.UnregisterAll();
        _groups.Clear();
        var menu = new ContextMenuStrip();
        foreach (var s in _config.Shortcuts)
        {
            menu.Items.Add(new ToolStripMenuItem(s.Label, null, (_, _) => Switch(s)) { ShortcutKeyDisplayString = s.Hotkey });

            if (!HotkeyWindow.TryParse(s.Hotkey, out uint mods, out uint vk, out bool doubleTap))
            {
                errors.Add($"Invalid hotkey \"{s.Hotkey}\" for {s.Label}.");
                continue;
            }
            var group = _groups.FirstOrDefault(g => g.Modifiers == mods && g.Vk == vk);
            if (group == null) _groups.Add(group = new HotkeyGroup(mods, vk, doubleTap));
            else if (group.DoubleTap != doubleTap)
            {
                errors.Add($"\"{s.Hotkey}\" ({s.Label}) uses the same key as a {(doubleTap ? "single" : "double")}-press shortcut.");
                continue;
            }
            group.Shortcuts.Add(s);
        }
        for (int i = 0; i < _groups.Count; i++)
            if (!_hotkeys.Register(i, _groups[i].Modifiers, _groups[i].Vk))
                errors.Add($"Hotkey {_groups[i].Shortcuts[0].Hotkey} is already taken by another app.");

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Show current input", null, (_, _) => ShowCurrentInput());
        menu.Items.Add("Open config", null, (_, _) => OpenConfig());
        menu.Items.Add("Reload config", null, (_, _) => LoadConfig());
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = StartupEnabled };
        startup.Click += (_, _) => ToggleStartup(startup);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Exit());

        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = menu;
        old?.Dispose();

        if (errors.Count > 0) Error(string.Join(Environment.NewLine, errors));
    }

    void Switch(Shortcut s)
    {
        using var mon = FindMonitor();
        if (mon != null) Switch(mon, s);
    }

    bool Switch(DdcMonitor mon, Shortcut s)
    {
        if (mon.TrySetVcp(_config.VcpCodeByte, s.Value))
        {
            _tray.ShowBalloonTip(1500, Program.AppName, $"Switched to {s.Label}", ToolTipIcon.Info);
            return true;
        }
        Error($"DDC/CI write failed: VCP 0x{_config.VcpCodeByte:X2} = {s.Value} on \"{mon.Description}\".");
        return false;
    }

    void ShowCurrentInput()
    {
        using var mon = FindMonitor();
        if (mon == null) return;
        if (!mon.TryGetVcp(DdcMonitor.InputSource, out uint raw, out _))
        {
            Error($"DDC/CI read of VCP 0x60 failed on \"{mon.Description}\".");
            return;
        }
        uint value = raw & 0xFF; // some monitors put junk in the high byte
        string? label = _config.Shortcuts.FirstOrDefault(s => s.Value == value)?.Label;
        _tray.ShowBalloonTip(3000, mon.Description,
            $"Current input: {value}{(label != null ? $" ({label})" : "")}", ToolTipIcon.Info);
    }

    DdcMonitor? FindMonitor()
    {
        var mon = DdcMonitor.Find(_config.MonitorMatch, Log.Write);
        if (mon == null) Error($"Monitor not found: nothing matches \"{_config.MonitorMatch}\" and no monitor answered DDC/CI.");
        return mon;
    }

    void OpenConfig()
    {
        try
        {
            if (!File.Exists(Program.ConfigPath)) Config.Load();
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{Program.ConfigPath}\""));
        }
        catch (Exception ex) { Error($"Could not open config.json: {ex.Message}"); }
    }

    static bool StartupEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Program.AppName) is string;
        }
    }

    void ToggleStartup(ToolStripMenuItem item)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (item.Checked) key.DeleteValue(Program.AppName, false);
            else key.SetValue(Program.AppName, $"\"{Environment.ProcessPath}\"");
            item.Checked = !item.Checked;
        }
        catch (Exception ex) { Error($"Could not change the startup setting: {ex.Message}"); }
    }

    void Error(string message)
    {
        Log.Write("ERROR " + message);
        _tray.ShowBalloonTip(5000, Program.AppName, message, ToolTipIcon.Error);
    }

    void Exit()
    {
        _hotkeys.UnregisterAll();
        _hotkeys.DestroyHandle();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    /// <summary>A small monitor glyph, so the tray icon is easy to spot.</summary>
    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.FillRectangle(Brushes.White, 1, 2, 14, 10);
            g.FillRectangle(Brushes.SteelBlue, 2, 3, 12, 8);
            g.FillRectangle(Brushes.White, 6, 12, 4, 1);
            g.FillRectangle(Brushes.White, 4, 13, 8, 2);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

// ---- Global hotkeys -------------------------------------------------------------------------

/// <summary>A hidden message-only window that receives WM_HOTKEY.</summary>
sealed class HotkeyWindow : NativeWindow
{
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    readonly List<int> _ids = [];
    public event Action<int>? Pressed;

    public HotkeyWindow() => CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // HWND_MESSAGE

    public bool Register(int id, uint modifiers, uint vk)
    {
        if (!RegisterHotKey(Handle, id, modifiers | MOD_NOREPEAT, vk)) return false;
        _ids.Add(id);
        return true;
    }

    public void UnregisterAll()
    {
        foreach (int id in _ids) UnregisterHotKey(Handle, id);
        _ids.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) Pressed?.Invoke((int)m.WParam);
        base.WndProc(ref m);
    }

    /// <summary>
    /// Parses "Ctrl+Alt+1", "Win+Shift+F9" and the like (WinForms Keys names), or the same chord
    /// written twice, "ScrollLock, ScrollLock", which means a double press.
    /// </summary>
    public static bool TryParse(string text, out uint modifiers, out uint vk, out bool doubleTap)
    {
        modifiers = 0; vk = 0; doubleTap = false;
        string[] chords = text.Split(',', StringSplitOptions.TrimEntries);
        if (chords.Length > 2 || !TryParseChord(chords[0], out modifiers, out vk)) return false;
        if (chords.Length == 1) return true;
        doubleTap = true;
        return TryParseChord(chords[1], out uint mods2, out uint vk2) && mods2 == modifiers && vk2 == vk;
    }

    static bool TryParseChord(string text, out uint modifiers, out uint vk)
    {
        modifiers = 0; vk = 0;
        foreach (string part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": case "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win": case "windows": modifiers |= MOD_WIN; break;
                default:
                    if (vk != 0) return false; // two non-modifier keys
                    string name = part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part; // "1" -> Keys.D1
                    if (name.Equals("ScrollLock", StringComparison.OrdinalIgnoreCase)) name = nameof(Keys.Scroll);
                    if (part.All(char.IsDigit) && part.Length > 1) return false; // reject raw numbers like "17"
                    if (!Enum.TryParse(name, true, out Keys key)) return false;
                    vk = (uint)(key & Keys.KeyCode);
                    break;
            }
        }
        return vk != 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
