using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using OrgExplorer.Workflow.Updates;

namespace OrgExplorer.Desktop;

public partial class MainWindow
{
    private string? placementPreferenceError;
    private string? retainedPlacementFailure;
    private long placementPreferenceErrorGeneration;

    private void ReportPlacementFailure(string message)
    {
        placementPreferenceError = message;
        placementPreferenceErrorGeneration++;
        ShowOperationalNotice();
    }

    private void InitializePlacement(IWindowPlacementNative native, Action<string>? diagnosticOverride)
    {
        var diagnostic = diagnosticOverride ?? ReportPlacementFailure;
        var directory = SettingsDirectory;
        var path = Path.Combine(directory, "window-placement.json");
        var failurePath = Path.Combine(directory, "window-placement-failure.txt");
        var lastMaximized = false;
        WindowPlacement? closingPlacement = null;
        var closeFailures = new List<string>();
        var saved = false;

        void ReportCloseFailure(string message, Exception error)
        {
            diagnostic(message + " " + error.Message);
            // Retain only fixed product copy and error codes, never paths, writing or exception messages.
            var errorCode = error is Win32Exception nativeError ? nativeError.NativeErrorCode : error.HResult;
            closeFailures.Add(message + $" ({error.GetType().Name}, 0x{errorCode:X8})");
        }

        if (diagnosticOverride is null)
        {
            try
            {
                using var file = new FileStream(failurePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length > 2048) throw new FormatException("Window-placement failure evidence is too large.");
                using var reader = new StreamReader(file);
                var evidence = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(evidence))
                    throw new FormatException("Window-placement failure evidence is empty.");
                retainedPlacementFailure = "Previous close: " + evidence;
                ShowOperationalNotice();
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                diagnostic("Window-placement failure evidence could not be read. " + error.Message);
            }
        }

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
            closeFailures.Clear();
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
                ReportCloseFailure("Window placement was NOT captured for saving.", error);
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
                saved = true;
            }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                ReportCloseFailure("Window placement was NOT saved; the previous durable preference is unchanged.", error);
            }
            finally
            {
                if (pending is not null)
                    try { File.Delete(pending); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        ReportCloseFailure("Window-placement staging file could not be removed.", error);
                    }
            }
        };
        Closed += (_, _) =>
        {
            if (diagnosticOverride is not null) return;
            string? pending = null;
            try
            {
                if (closeFailures.Count == 0)
                {
                    if (saved) File.Delete(failurePath);
                    return;
                }
                // One latest-close record; no lock waits, retries, modal UI or background work lost at shutdown.
                Directory.CreateDirectory(directory);
                pending = failurePath + "." + Guid.NewGuid().ToString("N") + ".pending";
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using var writer = new StreamWriter(file, leaveOpen: true);
                    writer.Write(string.Join("\n", closeFailures));
                    writer.Flush();
                    file.Flush(true);
                }
                File.Move(pending, failurePath, true);
            }
            catch (Exception error) when (IsPlacementFailure(error))
            {
                ReportEvidenceFailure("Window-placement failure evidence was NOT retained or cleared.", error);
            }
            finally
            {
                if (pending is not null)
                    try { File.Delete(pending); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        ReportEvidenceFailure("Window-placement failure-evidence staging file could not be removed.", error);
                    }
            }
        };

        void ReportEvidenceFailure(string message, Exception error)
        {
            diagnostic(message + " " + error.Message);
            Console.Error.WriteLine(message + $" ({error.GetType().Name}, 0x{error.HResult:X8})");
        }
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
