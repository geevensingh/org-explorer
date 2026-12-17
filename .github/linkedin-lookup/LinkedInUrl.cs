using System.Text.RegularExpressions;

namespace OrgExplorer.LinkedInLookup;

public static partial class LinkedInUrl
{
    [GeneratedRegex(@"^[a-z]{2,3}\.linkedin\.com$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionalHostPattern();

    [GeneratedRegex(@"^[a-zA-Z0-9\-\._~%]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();

    public static bool TryCanonicalize(string? rawUrl, out string canonicalUrl, out string? error)
    {
        canonicalUrl = "";
        error = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "LinkedIn profile URL is empty.";
            return false;
        }
        var trimmed = rawUrl.Trim();
        if (trimmed.Any(char.IsWhiteSpace) ||
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "LinkedIn profile URL must be an absolute https:// URL without whitespace.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
        {
            error = "LinkedIn profile URL must use the standard HTTPS LinkedIn host without credentials or custom ports.";
            return false;
        }
        var host = uri.Host.ToLowerInvariant();
        if (host != "linkedin.com" && host != "www.linkedin.com" && !RegionalHostPattern().IsMatch(host))
        {
            error = $"URL host '{uri.Host}' is not a LinkedIn domain.";
            return false;
        }
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !string.Equals(segments[0], "in", StringComparison.OrdinalIgnoreCase))
        {
            error = "LinkedIn profile URL must be a personal /in/<handle> profile path.";
            return false;
        }
        var handle = segments[1].Trim().ToLowerInvariant();
        if (handle.Length == 0 || !HandlePattern().IsMatch(handle))
        {
            error = $"LinkedIn profile handle '{segments[1]}' is invalid.";
            return false;
        }
        var candidate = $"https://www.linkedin.com/in/{handle}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var verified) || !verified.IsWellFormedOriginalString())
        {
            error = "Canonicalized LinkedIn URL is not a well-formed URI.";
            return false;
        }
        canonicalUrl = candidate;
        return true;
    }
}
