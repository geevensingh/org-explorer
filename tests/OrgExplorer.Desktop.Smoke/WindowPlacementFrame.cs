using System.Windows;

namespace OrgExplorer.Desktop.Smoke;

internal sealed record WindowPlacementFrame(Rect NormalBounds, Rect DisplayBounds, bool Maximized, bool Minimized)
{
    public void AssertMatches(WindowPlacementFrame expected)
    {
        if (Minimized || Maximized != expected.Maximized || !BoundsMatch(NormalBounds, expected.NormalBounds) ||
            !BoundsMatch(DisplayBounds, expected.DisplayBounds))
            throw new InvalidOperationException($"First displayed placement was {this}; expected {expected}.");
    }

    private static bool BoundsMatch(Rect actual, Rect expected) =>
        Math.Abs(actual.Left - expected.Left) <= 2 && Math.Abs(actual.Top - expected.Top) <= 2 &&
        Math.Abs(actual.Right - expected.Right) <= 2 && Math.Abs(actual.Bottom - expected.Bottom) <= 2;
}
