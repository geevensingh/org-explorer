using OrgExplorer.Desktop.Smoke;
using Xunit;

namespace OrgExplorer.Core.Tests;

public sealed class DesktopScenarioSelectionTests
{
    [Fact]
    [Trait("Category", "Runner")]
    public void Consolidated_manifest_declares_four_pr_journeys_and_three_isolated_ui_scale_scenarios()
    {
        var selection = new DesktopScenarioSelection(AppContext.BaseDirectory);
        var expectedSmoke = new[]
        {
            "smoke-profile-and-pixels",
            "smoke-notes-search-and-refresh",
            "smoke-lifecycle-and-updates",
            "smoke-responsive-layout"
        };
        Assert.Equal(expectedSmoke, selection.Smoke);
        Assert.Equal(expectedSmoke, selection.Select(null));
        Assert.Equal(["smoke-responsive-layout"], selection.HighResolution);
        Assert.Equal(["smoke-responsive-layout"], selection.Select("smoke-responsive-layout"));
        Assert.Equal(["scale-mutation-save-prefix"], selection.Select("--ui-scale-prefix"));
        Assert.Equal(["scale-mutation-delivery-tail", "scale-navigation-rendering"], selection.Select("--ui-scale-tail"));
        Assert.Equal(selection.Scale, selection.Select("--ui-scale-prefix").Concat(selection.Select("--ui-scale-tail")));
        Assert.Empty(selection.Select("--ui-scale-prefix").Intersect(selection.Select("--ui-scale-tail")));
        Assert.Empty(selection.Smoke.Intersect(selection.Scale));
        Assert.Equal(["scale-navigation-rendering"], selection.Select("scale-navigation-rendering"));
        Assert.Throws<ArgumentException>(() => selection.Select("--ui-scale"));
        Assert.Throws<ArgumentException>(() => selection.Select("--desktop-people"));
        Assert.Throws<ArgumentException>(() => selection.Select("--high-resolution-reading"));
        Assert.Throws<ArgumentException>(() => selection.Select("scale"));
        Assert.Throws<ArgumentException>(() => selection.Select("unknown"));
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""["dup","dup"]""")]
    [InlineData("""["smoke-profile-and-pixels",""]""")]
    [InlineData("""["smoke-profile-and-pixels","prefix"]""")]
    [Trait("Category", "Runner")]
    public void Empty_duplicate_or_overlapping_pr_manifests_are_refused_before_execution(string smokeManifest)
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "selection-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "DesktopScenarios.json"), smokeManifest);
            File.WriteAllText(Path.Combine(root, "UiScaleScenarios.json"), """["prefix","tail"]""");
            File.WriteAllText(Path.Combine(root, "UiScaleWorkers.json"), """{"prefix":["prefix"],"tail":["tail"]}""");
            Assert.Throws<InvalidOperationException>(() => new DesktopScenarioSelection(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("""{"prefix":["prefix"],"tail":["prefix"]}""")]
    [InlineData("""{"prefix":["prefix"],"tail":[]}""")]
    [InlineData("""{"prefix":["prefix"],"tail":["tail","replacement"]}""")]
    [InlineData("""{"prefix":["prefix"],"unknown":["tail"]}""")]
    [Trait("Category", "Runner")]
    public void Invalid_split_worker_union_is_refused_before_execution(string workers)
    {
        var root = Path.GetFullPath(Path.Combine(".test-workspaces", "selection-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "DesktopScenarios.json"), """["smoke-profile-and-pixels","smoke-responsive-layout"]""");
            File.WriteAllText(Path.Combine(root, "UiScaleScenarios.json"), """["prefix","tail"]""");
            File.WriteAllText(Path.Combine(root, "UiScaleWorkers.json"), workers);
            Assert.Throws<InvalidOperationException>(() => new DesktopScenarioSelection(root));
        }
        finally { Directory.Delete(root, true); }
    }
}
