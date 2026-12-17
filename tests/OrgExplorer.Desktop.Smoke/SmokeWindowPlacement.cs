using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace OrgExplorer.Desktop.Smoke;

internal static partial class Program
{
    private static void VerifyHostedWindowPlacement(string executable, string root)
    {
        var previous = Environment.GetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY");
        var directory = Path.Combine(root, "placement-settings");
        SmokeScenarioRunner.DisableStartupUpdates(directory);
        Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", directory);
        try
        {
            ResizeRect expected;
            using (var process = Launch(executable))
            {
                try
                {
                    // Window() deliberately maximizes; this journey must observe untouched startup.
                    var window = FindWindow(process);
                    Await(() => Status(window) == "Choose a Workspace.");
                    ResizeWindow(window, 820, 620);
                    var handle = (IntPtr)window.Current.NativeWindowHandle;
                    var info = new ResizeMonitorInfo { Size = Marshal.SizeOf<ResizeMonitorInfo>() };
                    if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info))
                        throw new InvalidOperationException("Placement smoke could not read the native work area.");
                    var transform = (TransformPattern)window.GetCurrentPattern(TransformPattern.Pattern);
                    transform.Move(info.WorkArea.Left + 40, info.WorkArea.Top + 40);
                    Await(() => Math.Abs(window.Current.BoundingRectangle.Left - info.WorkArea.Left - 40) < 2 &&
                        Math.Abs(window.Current.BoundingRectangle.Top - info.WorkArea.Top - 40) < 2);
                    expected = ReadSmokePlacement(handle).Normal;
                    Close(process);
                    if (process.ExitCode != 0) throw new InvalidOperationException("Placement normal close failed.");
                }
                finally { StopApplication(process); }
            }

            using (var process = Launch(executable))
            {
                try
                {
                    var window = FindWindow(process);
                    var handle = (IntPtr)window.Current.NativeWindowHandle;
                    AssertSmokePlacement(handle, expected, maximized: false);
                    ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern))
                        .SetWindowVisualState(WindowVisualState.Maximized);
                    Await(() => IsZoomed(handle));
                    Close(process);
                    if (process.ExitCode != 0) throw new InvalidOperationException("Placement maximized close failed.");
                }
                finally { StopApplication(process); }
            }

            using (var process = Launch(executable))
            {
                try
                {
                    var window = FindWindow(process);
                    var handle = (IntPtr)window.Current.NativeWindowHandle;
                    AssertSmokePlacement(handle, expected, maximized: true);
                    ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern))
                        .SetWindowVisualState(WindowVisualState.Normal);
                    AssertSmokePlacement(handle, expected, maximized: false);
                    var bounds = window.Current.BoundingRectangle;
                    var info = new ResizeMonitorInfo { Size = Marshal.SizeOf<ResizeMonitorInfo>() };
                    if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info))
                        throw new InvalidOperationException("Placement smoke could not verify native reachability.");
                    var work = new Rect(info.WorkArea.Left, info.WorkArea.Top,
                        info.WorkArea.Right - info.WorkArea.Left, info.WorkArea.Bottom - info.WorkArea.Top);
                    if (!work.Contains(bounds))
                        throw new InvalidOperationException("Restored normal window is not reachable inside the hosted work area.");
                    Close(process);
                }
                finally { StopApplication(process); }
            }
            Console.WriteLine("PASS: native ordinary close/relaunch restores normal bounds, maximized state, unmaximize bounds and work-area reachability.");
        }
        finally { Environment.SetEnvironmentVariable("ORG_EXPLORER_SETTINGS_DIRECTORY", previous); }
    }

    private static void AssertSmokePlacement(IntPtr handle, ResizeRect expected, bool maximized)
    {
        Await(() =>
        {
            var actual = ReadSmokePlacement(handle);
            return actual.ShowCommand == (maximized ? 3 : 1) && IsZoomed(handle) == maximized &&
                Math.Abs(actual.Normal.Left - expected.Left) <= 2 &&
                Math.Abs(actual.Normal.Top - expected.Top) <= 2 &&
                Math.Abs(actual.Normal.Right - expected.Right) <= 2 &&
                Math.Abs(actual.Normal.Bottom - expected.Bottom) <= 2;
        });
    }

    private static SmokePlacement ReadSmokePlacement(IntPtr handle)
    {
        var value = new SmokePlacement { Length = Marshal.SizeOf<SmokePlacement>() };
        if (!GetWindowPlacement(handle, ref value))
            throw new InvalidOperationException("Native placement observation failed: Win32 " + Marshal.GetLastWin32Error());
        return value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SmokePlacement
    {
        public int Length, Flags, ShowCommand;
        public DisplayPoint Minimum, Maximum;
        public ResizeRect Normal;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr handle, ref SmokePlacement placement);
}
