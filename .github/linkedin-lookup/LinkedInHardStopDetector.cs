namespace OrgExplorer.LinkedInLookup;

public static class LinkedInHardStopDetector
{
    private static readonly string[] BlockedUrlPathSegments =
    [
        "/login",
        "/uas/login",
        "/signup",
        "/checkpoint",
        "/authwall"
    ];

    private static readonly string[] ChallengeTextMarkers =
    [
        "security verification",
        "quick security check",
        "verify your identity",
        "complete this captcha",
        "captcha",
        "unusual activity",
        "commercial use limit",
        "too many requests",
        "temporarily restricted",
        "account has been restricted",
        "sign in to view"
    ];

    public static string? Detect(string? pageUrl, string? pageText, int? httpStatusCode)
    {
        if (httpStatusCode is 429 or 999)
            return $"LinkedIn returned HTTP {httpStatusCode} (rate limit or anti-automation refusal).";

        if (!string.IsNullOrWhiteSpace(pageUrl) &&
            Uri.TryCreate(pageUrl.Trim(), UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.ToLowerInvariant();
            foreach (var marker in BlockedUrlPathSegments)
            {
                if (path == marker || path.StartsWith(marker + "/", StringComparison.Ordinal))
                    return $"LinkedIn redirected to '{uri.AbsolutePath}' (authentication wall or security challenge).";
            }
        }

        if (!string.IsNullOrWhiteSpace(pageText))
        {
            var lower = pageText.ToLowerInvariant();
            foreach (var marker in ChallengeTextMarkers)
            {
                if (lower.Contains(marker, StringComparison.Ordinal))
                    return $"LinkedIn displayed a security challenge, authwall, or limit warning ('{marker}').";
            }
        }

        return null;
    }
}
