using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OrgExplorer.Desktop;

internal sealed record WindowPlacement(Rect NormalBounds, double Dpi, bool Maximized)
{
    public WindowPlacement Recover(IReadOnlyList<PlacementDisplay> displays, double minWidth, double minHeight)
    {
        if (displays.Count == 0) throw new FormatException("No usable display is available.");
        foreach (var display in displays)
            new WindowPlacement(display.WorkArea, display.Dpi, false).Validate();
        if (NormalBounds.Width >= minWidth * Dpi / 96 && NormalBounds.Height >= minHeight * Dpi / 96 &&
            displays.Where(display => display.WorkArea.IntersectsWith(NormalBounds)).All(display => display.Dpi == Dpi) &&
            IsCoveredByWorkAreas(NormalBounds, displays))
            return this;
        var displayToUse = displays.OrderByDescending(display =>
        {
            var intersection = Rect.Intersect(NormalBounds, display.WorkArea);
            return intersection.IsEmpty ? 0 : intersection.Width * intersection.Height;
        }).ThenBy(display =>
        {
            var x = Math.Clamp(NormalBounds.Left + NormalBounds.Width / 2, display.WorkArea.Left, display.WorkArea.Right);
            var y = Math.Clamp(NormalBounds.Top + NormalBounds.Height / 2, display.WorkArea.Top, display.WorkArea.Bottom);
            return Math.Pow(x - NormalBounds.Left - NormalBounds.Width / 2, 2) +
                Math.Pow(y - NormalBounds.Top - NormalBounds.Height / 2, 2);
        }).First();
        var work = displayToUse.WorkArea;
        var width = Math.Max(minWidth * displayToUse.Dpi / 96,
            Math.Min(NormalBounds.Width * displayToUse.Dpi / Dpi, work.Width));
        var height = Math.Max(minHeight * displayToUse.Dpi / 96,
            Math.Min(NormalBounds.Height * displayToUse.Dpi / Dpi, work.Height));
        var left = Math.Clamp(NormalBounds.Left, work.Left, Math.Max(work.Left, work.Right - width));
        var top = Math.Clamp(NormalBounds.Top, work.Top, Math.Max(work.Top, work.Bottom - height));
        return new(new Rect(left, top, width, height), displayToUse.Dpi, Maximized);
    }

    private static bool IsCoveredByWorkAreas(Rect bounds, IReadOnlyList<PlacementDisplay> displays)
    {
        // Subtract work areas rather than their bounding box, which could hide gaps or taskbars.
        List<Rect> uncovered = [bounds];
        foreach (var display in displays)
        {
            var remaining = new List<Rect>();
            foreach (var region in uncovered)
            {
                var covered = Rect.Intersect(region, display.WorkArea);
                if (covered.IsEmpty || covered.Width == 0 || covered.Height == 0)
                {
                    remaining.Add(region);
                    continue;
                }
                if (covered.Top > region.Top)
                    remaining.Add(new(region.Left, region.Top, region.Width, covered.Top - region.Top));
                if (covered.Bottom < region.Bottom)
                    remaining.Add(new(region.Left, covered.Bottom, region.Width, region.Bottom - covered.Bottom));
                if (covered.Left > region.Left)
                    remaining.Add(new(region.Left, covered.Top, covered.Left - region.Left, covered.Height));
                if (covered.Right < region.Right)
                    remaining.Add(new(covered.Right, covered.Top, region.Right - covered.Right, covered.Height));
            }
            uncovered = remaining;
            if (uncovered.Count == 0) return true;
        }
        return false;
    }

    public void Validate()
    {
        if (NormalBounds.IsEmpty || !double.IsFinite(NormalBounds.Left) || !double.IsFinite(NormalBounds.Top) ||
            !double.IsFinite(NormalBounds.Width) || !double.IsFinite(NormalBounds.Height) ||
            NormalBounds.Width <= 0 || NormalBounds.Height <= 0 || !double.IsFinite(Dpi) || Dpi <= 0 ||
            Math.Abs(NormalBounds.Left) > 1000000 || Math.Abs(NormalBounds.Top) > 1000000 ||
            NormalBounds.Width > 1000000 || NormalBounds.Height > 1000000 || Dpi > 960)
            throw new FormatException("Window placement requires usable finite bounds and DPI.");
    }
}

internal sealed record PlacementDisplay(Rect WorkArea, double Dpi);

internal interface IWindowPlacementNative
{
    bool IsReady(Window window);
    IReadOnlyList<PlacementDisplay> GetDisplays();
    WindowPlacement Capture(Window window, bool maximized);
    void Restore(Window window, WindowPlacement placement);
}

internal sealed class WindowPlacementNative : IWindowPlacementNative
{
    public bool IsReady(Window window) => new WindowInteropHelper(window).Handle != IntPtr.Zero;

    public IReadOnlyList<PlacementDisplay> GetDisplays()
    {
        var displays = new List<PlacementDisplay>();
        Exception? failure = null;
        MonitorCallback callback = (monitor, _, _, _) =>
        {
            try
            {
                var info = ReadMonitor(monitor);
                var result = GetDpiForMonitor(monitor, 0, out var dpi, out _);
                if (result != 0) throw new Win32Exception(result, "GetDpiForMonitor failed.");
                displays.Add(new(info.Work.ToRect(), dpi));
                return true;
            }
            catch (Exception error) when (error is Win32Exception or ArgumentException)
            {
                // Do not unwind managed exceptions through the unmanaged enumeration callback.
                failure = error;
                return false;
            }
        };
        var succeeded = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        if (failure is not null) throw failure;
        if (!succeeded)
            throw NativeFailure("EnumDisplayMonitors");
        return displays;
    }

    public WindowPlacement Capture(Window window, bool maximized)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var value = ReadPlacement(handle);
        var info = ReadMonitor(MonitorFromWindow(handle, 2));
        var rect = value.Normal.ToRect();
        // WINDOWPLACEMENT uses workspace pixels, not screen pixels or WPF DIPs.
        rect.Offset(info.Work.Left - info.Monitor.Left, info.Work.Top - info.Monitor.Top);
        var dpi = GetDpiForWindow(handle);
        if (dpi == 0) throw NativeFailure("GetDpiForWindow");
        return new(rect, dpi, maximized);
    }

    public void Restore(Window window, WindowPlacement placement)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var rect = placement.NormalBounds;
        var nativeRect = NativeRect.FromRect(rect);
        var info = ReadMonitor(MonitorFromRect(ref nativeRect, 2));
        rect.Offset(info.Monitor.Left - info.Work.Left, info.Monitor.Top - info.Work.Top);
        var value = new NativePlacement
        {
            Length = Marshal.SizeOf<NativePlacement>(),
            ShowCommand = placement.Maximized ? 3 : 1,
            Minimum = new NativePoint { X = -1, Y = -1 },
            Maximum = new NativePoint { X = -1, Y = -1 },
            Normal = NativeRect.FromRect(rect)
        };
        if (!SetWindowPlacement(handle, ref value)) throw NativeFailure("SetWindowPlacement");
        if (ReadPlacement(handle).ShowCommand != (placement.Maximized ? 3 : 1) ||
            IsIconic(handle) || IsZoomed(handle) != placement.Maximized)
            throw new FormatException("Native window placement did not restore the requested non-minimized state.");
        if (!GetWindowRect(handle, out var actual)) throw NativeFailure("GetWindowRect");
        var bounds = actual.ToRect();
        var work = info.Work.ToRect();
        var reachable = Rect.Intersect(bounds, work);
        if (reachable.IsEmpty || reachable.Width < Math.Min(100 * placement.Dpi / 96, work.Width) ||
            reachable.Height < Math.Min(100 * placement.Dpi / 96, work.Height) ||
            bounds.Top > work.Bottom - Math.Min(32 * placement.Dpi / 96, work.Height))
            throw new FormatException("Native window placement is not reachable on the selected display.");
    }

    private static NativePlacement ReadPlacement(IntPtr handle)
    {
        var value = new NativePlacement { Length = Marshal.SizeOf<NativePlacement>() };
        if (!GetWindowPlacement(handle, ref value)) throw NativeFailure("GetWindowPlacement");
        return value;
    }

    private static MonitorInfo ReadMonitor(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) throw NativeFailure("GetMonitorInfo");
        return info;
    }

    private static Win32Exception NativeFailure(string operation) =>
        new(Marshal.GetLastWin32Error(), operation + " failed.");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, (double)Right - Left, (double)Bottom - Top);
        public static NativeRect FromRect(Rect rect) => new()
        {
            Left = (int)Math.Round(rect.Left), Top = (int)Math.Round(rect.Top),
            Right = (int)Math.Round(rect.Right), Bottom = (int)Math.Round(rect.Bottom)
        };
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePlacement
    {
        public int Length, Flags, ShowCommand;
        public NativePoint Minimum, Maximum;
        public NativeRect Normal;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr handle, ref NativePlacement placement);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr handle, ref NativePlacement placement);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr handle);
}
