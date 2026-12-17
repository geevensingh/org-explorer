using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private void InitializePlacement(IWindowPlacementNative native, Action<string> diagnostic)
    {
        var directory = SettingsDirectory;
        var path = Path.Combine(directory, "window-placement.json");
        var lastMaximized = false;
        WindowPlacement? closingPlacement = null;

        void Restore()
        {
            var defaults = (Left, Top, Width, Height);
            try
            {
                PlacementPreference? preference;
                try { preference = JsonSerializer.Deserialize<PlacementPreference>(File.ReadAllBytes(path), PlacementJson); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return; }
                if (preference is null || preference.SchemaVersion != 1)
                    throw new FormatException("Invalid window-placement preference.");
                var placement = preference.ToPlacement();
                placement.Validate();
                placement = placement.Recover(native.GetDisplays(), MinWidth, MinHeight);
                native.Restore(this, placement);
                lastMaximized = placement.Maximized;
            }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                WindowState = WindowState.Normal;
                Left = defaults.Left;
                Top = defaults.Top;
                Width = defaults.Width;
                Height = defaults.Height;
                diagnostic("Window placement was NOT restored; startup defaults retained. " + error.Message);
            }
        }

        SourceInitialized += (_, _) => Restore();
        if (native.IsReady(this)) Restore();
        var stateProperty = DependencyPropertyDescriptor.FromProperty(WindowStateProperty, typeof(Window))!;
        EventHandler stateChanged = (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
                lastMaximized = WindowState == WindowState.Maximized;
        };
        stateProperty.AddValueChanged(this, stateChanged);
        Closing += (_, e) =>
        {
            closingPlacement = null;
            if (e.Cancel || forceCloseForTest || updateInstaller?.Status == UpdateInstallStatus.Restarting ||
                !native.IsReady(this)) return;
            try
            {
                closingPlacement = native.Capture(this, lastMaximized);
                closingPlacement.Validate();
            }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                closingPlacement = null;
                diagnostic("Window placement was NOT captured for saving. " + error.Message);
            }
        };
        Closed += (_, _) =>
        {
            stateProperty.RemoveValueChanged(this, stateChanged);
            if (closingPlacement is not { } placement) return;
            string? pending = null;
            try
            {
                Directory.CreateDirectory(directory);
                using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, PlacementPreference.FromPlacement(placement), PlacementJson);
                    file.Flush(true);
                }
                File.Move(pending, path, true);
            }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                diagnostic("Window placement was NOT saved; the previous durable preference is unchanged. " + error.Message);
            }
            finally
            {
                if (pending is not null)
                    try { File.Delete(pending); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        diagnostic("Window-placement staging file could not be removed. " + error.Message);
                    }
            }
        };
    }

    private static bool IsPlacementFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or FormatException or
            ArgumentException or Win32Exception;

    private static readonly JsonSerializerOptions PlacementJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record PlacementPreference(
        [property: JsonRequired] int SchemaVersion,
        [property: JsonRequired] double Left,
        [property: JsonRequired] double Top,
        [property: JsonRequired] double Width,
        [property: JsonRequired] double Height,
        [property: JsonRequired] double Dpi,
        [property: JsonRequired] bool Maximized)
    {
        public WindowPlacement ToPlacement() => new(new Rect(Left, Top, Width, Height), Dpi, Maximized);
        public static PlacementPreference FromPlacement(WindowPlacement placement) =>
            new(1, placement.NormalBounds.Left, placement.NormalBounds.Top, placement.NormalBounds.Width,
                placement.NormalBounds.Height, placement.Dpi, placement.Maximized);
    }
}
