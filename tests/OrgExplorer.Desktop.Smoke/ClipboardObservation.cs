using System.Runtime.InteropServices;

namespace OrgExplorer.Desktop.Smoke;

internal static class ClipboardObservation
{
    internal static void AwaitText(string expected, Func<string> readText, Action<Func<bool>> awaitState) =>
        AwaitText(text => text == expected, readText, awaitState);

    internal static string AwaitText(Func<string, bool> matchesText, Func<string> readText, Action<Func<bool>> awaitState,
        OpeningClipboardDiagnostic? diagnostic = null)
    {
        COMException? lastUnavailable = null;
        string? matchedText = null;
        var lastRead = "not attempted";
        try
        {
            awaitState(() =>
            {
                if (matchedText is not null) return true;
                string text;
                try
                {
                    text = diagnostic is null ? readText() : diagnostic.ReadText(readText);
                }
                catch (COMException error) when (error.HResult == unchecked((int)0x800401D0))
                {
                    lastUnavailable = error;
                    lastRead = "unavailable: 0x800401D0 (CLIPBRD_E_CANT_OPEN)";
                    return false;
                }
                var matches = matchesText(text);
                lastRead = matches ? "available, expected text" : "available, different text";
                if (matches) matchedText = text;
                return matches;
            });
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException(
                $"The actual clipboard did not receive the expected text within 20 seconds. Last read: {lastRead}.",
                lastUnavailable is null ? error : new AggregateException(error, lastUnavailable));
        }
        return matchedText ?? throw new InvalidOperationException("The clipboard wait completed without matching text.");
    }
}
