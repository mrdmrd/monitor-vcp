using System.Runtime.InteropServices;

namespace VcpSwitch;

/// <summary>
/// One physical monitor reached through the Windows Monitor Configuration API (dxva2.dll).
/// Dispose it to release the physical monitor handle.
/// </summary>
sealed class DdcMonitor : IDisposable
{
    /// <summary>VCP code for "Input Source" in the MCCS standard.</summary>
    public const byte InputSource = 0x60;

    PHYSICAL_MONITOR _pm;

    public int Index { get; }
    public string Description => _pm.szPhysicalMonitorDescription;

    DdcMonitor(PHYSICAL_MONITOR pm, int index) { _pm = pm; Index = index; }

    /// <summary>Every physical monitor on every display, in enumeration order.</summary>
    public static List<DdcMonitor> GetAll()
    {
        var hmonitors = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) => { hmonitors.Add(h); return true; }, IntPtr.Zero);

        var result = new List<DdcMonitor>();
        foreach (var h in hmonitors)
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out uint count) || count == 0) continue;
            var physical = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(h, count, physical)) continue;
            foreach (var pm in physical) result.Add(new DdcMonitor(pm, result.Count));
        }
        return result;
    }

    /// <summary>
    /// The first monitor whose description contains <paramref name="match"/>; otherwise the first
    /// monitor that answers a DDC/CI read of VCP 0x60. Returns null if neither exists.
    /// </summary>
    public static DdcMonitor? Find(string match, Action<string> log)
    {
        var all = GetAll();
        DdcMonitor? pick = string.IsNullOrWhiteSpace(match)
            ? null
            : all.FirstOrDefault(m => m.Description.Contains(match, StringComparison.OrdinalIgnoreCase));

        if (pick == null)
        {
            pick = all.FirstOrDefault(m => m.TryGetVcp(InputSource, out _, out _));
            if (pick != null)
                log($"No monitor matches \"{match}\"; using monitor #{pick.Index} \"{pick.Description}\", the first that answers DDC/CI.");
        }

        foreach (var m in all) if (m != pick) m.Dispose();
        return pick;
    }

    /// <summary>Reads a VCP feature. DDC/CI is slow and flaky, so it tries up to three times.</summary>
    public bool TryGetVcp(byte code, out uint current, out uint max)
    {
        current = max = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetVCPFeatureAndVCPFeatureReply(_pm.hPhysicalMonitor, code, IntPtr.Zero, out current, out max)) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>Writes a VCP feature, trying up to three times.</summary>
    public bool TrySetVcp(byte code, uint value)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (SetVCPFeature(_pm.hPhysicalMonitor, code, value)) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    public void Dispose()
    {
        if (_pm.hPhysicalMonitor == IntPtr.Zero) return;
        DestroyPhysicalMonitors(1, [_pm]);
        _pm.hPhysicalMonitor = IntPtr.Zero;
    }

    // ---- Native API ----------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool DestroyPhysicalMonitors(uint count, [In] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool SetVCPFeature(IntPtr hMonitor, byte code, uint value);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr hMonitor, byte code, IntPtr codeType, out uint current, out uint max);
}
