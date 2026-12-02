using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class OpeningWindowDiscoveryTests
{
    [Fact]
    [Trait("Category", "Runner")]
    public void Captured_loading_window_without_Explorer_controls_is_discoverable()
    {
        var controls = new HashSet<string>(StringComparer.Ordinal)
        {
            "TitleBar", "SystemMenuBar", "WorkspaceOpening", "OpeningLocation", "OpeningStep",
            "OpeningCompleted", "OpeningElapsed", "OpeningSlow", "OpeningDetails", "CopyOpeningDiagnostics"
        };
        Assert.True(ControlReadiness.IsApplicationWindow(controls.Contains, allowOpening: true),
            "Run 46200631022 compatibility-settings captured an actual loading window without OpenSettings.");
        Assert.False(ControlReadiness.IsApplicationWindow(controls.Contains));
        Assert.False(ControlReadiness.IsApplicationWindow(id => id == "TitleBar", allowOpening: true));
    }
}
