using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OrgExplorer.TestFixtures;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void CaptureFailureEvidence(AutomationElement window, string state)
    {
        try { CaptureVisualEvidence(window, state); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
            ElementNotAvailableException or InvalidOperationException or ArgumentException or COMException)
        {
            Console.Error.WriteLine($"Failure frame '{state}' could not be captured: {error}");
        }
    }

    private static void ValidateVisualEvidenceState(string state)
    {
        if (!Regex.IsMatch(state, "^[a-z0-9]+(?:-[a-z0-9]+)*$"))
            throw new ArgumentException("Visual evidence requires a descriptive, path-safe state name.", nameof(state));
    }

    private static void CaptureWindowIconEvidence(AutomationElement window, string executable, string state)
    {
        var handle = (IntPtr)window.Current.NativeWindowHandle;
        using var input = new MemoryStream(NativeIconResource.ReadExecutableIcon(executable), false);
        var expected = new IconBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource Read(uint kind)
        {
            if (SendIconMessage(handle, 0x7f, (IntPtr)kind, IntPtr.Zero, 2, 1000, out var icon) == IntPtr.Zero ||
                icon == IntPtr.Zero)
                throw new InvalidOperationException("The real WPF window did not expose its small/large native icon.");
            var actual = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var frame = expected.Frames.SingleOrDefault(frame =>
                frame.PixelWidth == actual.PixelWidth && frame.PixelHeight == actual.PixelHeight)
                ?? throw new InvalidOperationException("The actual window icon has no matching native C1 frame.");
            static byte[] Pixels(BitmapSource source)
            {
                var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
                var bytes = new byte[converted.PixelWidth * converted.PixelHeight * 4];
                converted.CopyPixels(bytes, converted.PixelWidth * 4, 0);
                return bytes;
            }
            var actualPixels = Pixels(actual);
            var expectedPixels = Pixels(frame);
            if (actualPixels.Where((value, index) => Math.Abs(value - expectedPixels[index]) > 2).Any())
                throw new InvalidOperationException("The actual window/taskbar HICON differs from the produced C1 frame.");
            actual.Freeze();
            return actual;
        }
        var small = Read(0);
        var large = Read(1);
        Console.WriteLine($"PASS: WM_GETICON small ({small.PixelWidth}x{small.PixelHeight}) and large ({large.PixelWidth}x{large.PixelHeight}) match native C1 frames.");
        CaptureVisualEvidence(window, "native-icon-" + state + "-" + window.Current.ProcessId + "-monitor",
            captureMonitor: true);
    }

    private static void CaptureVisualEvidence(AutomationElement window, string state, bool captureMonitor = false)
    {
        ValidateVisualEvidenceState(state);
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.Capture);
        var desktop = new Rect(GetSystemMetrics(76), GetSystemMetrics(77),
            GetSystemMetrics(78), GetSystemMetrics(79));
        var windowBounds = window.Current.BoundingRectangle;
        var bounds = Rect.Intersect(windowBounds, desktop);
        if (window.Current.IsOffscreen || bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1)
            throw new InvalidOperationException("Visual evidence requires a visible window on an unlocked interactive desktop.");
        if (captureMonitor)
        {
            var handle = (IntPtr)window.Current.NativeWindowHandle;
            var monitor = MonitorFromWindow(handle, 2);
            if (handle == IntPtr.Zero || monitor == IntPtr.Zero)
                throw new InvalidOperationException("Cannot identify the visible application's actual monitor.");
            var info = new ResizeMonitorInfo { Size = Marshal.SizeOf<ResizeMonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read the application monitor bounds.");
            var monitorBounds = new Rect(info.Monitor.Left, info.Monitor.Top,
                info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top);
            bounds = Rect.Intersect(monitorBounds, desktop);
            if (bounds.IsEmpty || bounds != monitorBounds)
                throw new InvalidOperationException("Visual evidence cannot capture the complete application monitor.");
        }
        var left = (int)Math.Floor(bounds.Left);
        var top = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - left;
        var height = (int)Math.Ceiling(bounds.Bottom) - top;
        var path = Path.Combine(Path.GetDirectoryName(diagnostics)!,
            Path.GetFileNameWithoutExtension(diagnostics) + "-" + state);
        if (File.Exists(path + ".png") || File.Exists(path + ".json"))
            throw new InvalidOperationException("Visual evidence must not overwrite an earlier observation: " + path);

        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read actual desktop pixels.");
        var memory = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            bitmap = CreateCompatibleBitmap(screen, width, height);
            if (bitmap == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            previous = SelectObject(memory, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!BitBlt(memory, 0, 0, width, height, screen, left, top, 0x40CC0020))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Actual desktop pixel capture failed.");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Imaging.CreateBitmapSourceFromHBitmap(
                bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions())));
            using (var output = File.Create(path + ".png")) encoder.Save(output);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }

        using var process = Process.GetProcessById(window.Current.ProcessId);
        var executable = process.MainModule?.FileName
            ?? throw new InvalidOperationException("Cannot identify the application captured in visual evidence.");
        using var input = File.OpenRead(executable);
        File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
        {
            state,
            scope = captureMonitor ? "application-monitor" : "application-window",
            capturedAt = DateTimeOffset.UtcNow,
            revision = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            runAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            executable,
            executableSha256 = Convert.ToHexString(SHA256.HashData(input)),
            dpi = GetDpiForWindow((IntPtr)window.Current.NativeWindowHandle),
            windowBounds = new { windowBounds.X, windowBounds.Y, windowBounds.Width, windowBounds.Height },
            capturedBounds = new { left, top, width, height },
            source = "Actual desktop pixels; not an offscreen control render or visual acceptance."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static double ScreenContrast(Rect bounds)
    {
        using var observed = HarnessRuntime.Measure(HarnessRuntime.Work.Pixels);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("The rendered backdrop sample is empty.");
        var left = (int)Math.Floor(bounds.Left);
        var top = (int)Math.Floor(bounds.Top);
        var width = (int)Math.Ceiling(bounds.Right) - left;
        var height = (int)Math.Ceiling(bounds.Bottom) - top;
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("Actual desktop pixels are unavailable.");
        var memory = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memory = CreateCompatibleDC(dc);
            bitmap = CreateCompatibleBitmap(dc, width, height);
            if (memory == IntPtr.Zero || bitmap == IntPtr.Zero)
                throw new InvalidOperationException("Actual contrast capture could not allocate its pixel buffer.");
            previous = SelectObject(memory, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1) ||
                !BitBlt(memory, 0, 0, width, height, dc, left, top, 0x40CC0020))
                throw new InvalidOperationException("Actual desktop contrast capture failed.");
            var minimum = 255d;
            var maximum = 0d;
            for (var y = (int)Math.Ceiling(bounds.Top); y < bounds.Bottom; y += 6)
                for (var x = (int)Math.Ceiling(bounds.Left); x < bounds.Right; x += 6)
                {
                    var color = GetPixel(memory, x - left, y - top);
                    if (color == uint.MaxValue)
                        throw new InvalidOperationException("Actual backdrop pixels are unavailable on this desktop.");
                    var luminance = ((color & 255) + ((color >> 8) & 255) + ((color >> 16) & 255)) / 3d;
                    minimum = Math.Min(minimum, luminance);
                    maximum = Math.Max(maximum, luminance);
                }
            return maximum - minimum;
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, dc);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDeviceNative
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayMonitorNative
    {
        public int Size;
        public ResizeRect Monitor, WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayModeNative
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TrueTypeOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels;
        public uint BitsPerPixel, Width, Height, DisplayFlags, Frequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayPoint { public int X, Y; }

    private static void AssertDisplayInterop()
    {
        if (Marshal.SizeOf<DisplayDeviceNative>() != 840 || Marshal.SizeOf<DisplayMonitorNative>() != 104 ||
            Marshal.SizeOf<DisplayModeNative>() != 220 ||
            Marshal.OffsetOf<DisplayModeNative>(nameof(DisplayModeNative.Fields)).ToInt32() != 72 ||
            Marshal.OffsetOf<DisplayModeNative>(nameof(DisplayModeNative.Width)).ToInt32() != 172 ||
            Marshal.OffsetOf<DisplayModeNative>(nameof(DisplayModeNative.Frequency)).ToInt32() != 184)
            throw new InvalidOperationException("Native display structures do not match the Windows SDK ABI; no display operation is safe.");
    }

    private sealed class WindowsHostedDisplay : IHostedDisplay
    {
        private readonly Dictionary<HostedDisplayMode, DisplayModeNative> modes = [];

        private static DisplayModeNative NewMode() => new() { Size = (ushort)Marshal.SizeOf<DisplayModeNative>(), DriverExtra = 0 };
        private static HostedDisplayMode Describe(DisplayModeNative mode) =>
            new((int)mode.Width, (int)mode.Height, (int)mode.BitsPerPixel, (int)mode.Frequency);

        public HostedDisplayState Read()
        {
            AssertDisplayInterop();
            var monitor = MonitorFromPoint(new DisplayPoint { X = 0, Y = 0 }, 2);
            var info = new DisplayMonitorNative { Size = Marshal.SizeOf<DisplayMonitorNative>() };
            if (monitor == IntPtr.Zero || !GetDisplayMonitorInfo(monitor, ref info) || string.IsNullOrWhiteSpace(info.Device))
                throw new InvalidOperationException("Cannot identify the actual primary display monitor/device.");
            var current = NewMode();
            if (!EnumDisplaySettings(info.Device, -1, ref current, 0) ||
                GetDpiForMonitor(monitor, 0, out var x, out var y) != 0 || x != y)
                throw new InvalidOperationException("Cannot read actual current display mode and effective DPI.");
            return new(info.Device, Describe(current), info.Monitor.Right - info.Monitor.Left,
                info.Monitor.Bottom - info.Monitor.Top, info.WorkArea.Right - info.WorkArea.Left,
                info.WorkArea.Bottom - info.WorkArea.Top, (int)x, GetSystemMetrics(59), GetSystemMetrics(60));
        }

        public IReadOnlyList<HostedDisplayMode> AdvertisedModes(string device)
        {
            var found = false;
            var count = 0;
            for (; count < 16; count++)
            {
                var adapter = new DisplayDeviceNative { Size = Marshal.SizeOf<DisplayDeviceNative>() };
                if (!EnumDisplayDevices(null, (uint)count, ref adapter, 0)) break;
                if (adapter.Name.Equals(device, StringComparison.OrdinalIgnoreCase) && (adapter.Flags & 5) == 5)
                {
                    found = true;
                    Console.WriteLine($"Hosted primary display: {adapter.Name}; {adapter.Description}; flags=0x{adapter.Flags:X}.");
                }
            }
            if (!found || count == 16)
                throw new InvalidOperationException("Actual primary display device was not completely enumerated; no mode will be applied.");
            modes.Clear();
            for (var index = 0; index < 256; index++)
            {
                var mode = NewMode();
                if (!EnumDisplaySettings(device, index, ref mode, 0)) return modes.Keys.ToArray();
                modes.TryAdd(Describe(mode), mode);
            }
            throw new InvalidOperationException("Advertised display modes exceeded the bounded enumeration; no mode will be applied.");
        }

        public int Test(string device, HostedDisplayMode mode) => Change(device, mode, 2);
        public int Apply(string device, HostedDisplayMode mode) => Change(device, mode, 0);

        private int Change(string device, HostedDisplayMode requested, uint flags)
        {
            if (!modes.TryGetValue(requested, out var mode))
                throw new InvalidOperationException("Display mode was not advertised; synthetic mode changes are forbidden.");
            mode.DriverExtra = 0;
            mode.Fields &= 0x7C0000;
            if ((mode.Fields & 0x180000) != 0x180000)
                throw new InvalidOperationException("Advertised display mode lacks valid width/height fields.");
            return ChangeDisplaySettings(device, ref mode, IntPtr.Zero, flags, IntPtr.Zero);
        }
    }

    private static int ConfigureDisplay(string command)
    {
        var directory = Environment.GetEnvironmentVariable("DESKTOP_RESULTS_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("Display verification requires an explicit absolute results directory.");
        var results = Path.GetFullPath(directory);
        Directory.CreateDirectory(results);
        var display = new WindowsHostedDisplay();
        HostedDisplayState state;
        if (command == "--prepare-high-resolution")
            state = HostedDisplayPreparation.Prepare(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"),
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT"), Environment.GetEnvironmentVariable("RUNNER_OS"),
                display, Await);
        else
        {
            state = display.Read();
            if (command == "--verify-high-resolution") HostedDisplayPreparation.Verify(state);
            else HostedDisplayPreparation.VerifyOrdinary(state);
        }
        File.WriteAllText(Path.Combine(results, "display.json"),
            JsonSerializer.Serialize(new { schemaVersion = 1, command, state }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS: {command}: {state}. Dynamic preparation is confined to the disposable hosted VM; no registry mode was written.");
        return 0;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendIconMessage(IntPtr window, uint message, IntPtr kind, IntPtr parameter,
        uint flags, uint timeout, out IntPtr icon);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDeviceNative result, uint flags);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string device, int index, ref DisplayModeNative mode, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    private static extern bool GetDisplayMonitorInfo(IntPtr monitor, ref DisplayMonitorNative info);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(DisplayPoint point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettings(string device, ref DisplayModeNative mode, IntPtr window, uint flags, IntPtr parameters);
}
