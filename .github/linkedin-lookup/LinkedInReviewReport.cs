using System.Globalization;
using System.Text;

namespace OrgExplorer.LinkedInLookup;

public sealed record ReviewSummary(
    int Matched,
    int Ambiguous,
    int NoMatch,
    int Declined,
    int SkippedExisting,
    int SkippedArchived,
    int SkippedVendor,
    int SkippedCooldown,
    int RemainingInSubtree);

public sealed record ReviewItem(
    string Email,
    string DisplayLabel,
    string? DirectoryName,
    string? PreferredName,
    string? JobTitle,
    string? Department,
    string? OfficeState,
    string? OfficeCountry,
    string? ExpectedEmployer,
    string Outcome,
    string Reason,
    IReadOnlyList<EvaluatedCandidate> Candidates,
    string? SearchUrl = null,
    IReadOnlyList<string>? FallbackSearchUrls = null,
    IReadOnlyList<string>? Warnings = null);

public sealed record ReviewDocument(
    int SchemaVersion,
    Guid RunId,
    Guid WorkspaceId,
    Guid SnapshotRevision,
    string SyncPath,
    DateTimeOffset CreatedAt,
    string CompletionReason,
    string? StopReason,
    ReviewSummary Summary,
    IReadOnlyList<ReviewItem> Items);

internal static class LinkedInReviewReport
{
    public static string RenderMarkdown(ReviewDocument doc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# LinkedIn lookup review");
        sb.AppendLine();
        sb.AppendLine($"- **Run ID:** `{doc.RunId:D}`");
        sb.AppendLine($"- **Workspace ID:** `{doc.WorkspaceId:D}`");
        sb.AppendLine($"- **Snapshot revision:** `{doc.SnapshotRevision:D}`");
        sb.AppendLine($"- **Created (UTC):** `{doc.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}`");
        sb.AppendLine($"- **Completion reason:** `{doc.CompletionReason}`");
        if (!string.IsNullOrWhiteSpace(doc.StopReason))
            sb.AppendLine($"- **Stop reason:** {EscapeMarkdownText(doc.StopReason)}");
        sb.AppendLine();
        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.AppendLine($"- Matched: {doc.Summary.Matched}");
        sb.AppendLine($"- Ambiguous: {doc.Summary.Ambiguous}");
        sb.AppendLine($"- No match: {doc.Summary.NoMatch}");
        sb.AppendLine($"- Declined: {doc.Summary.Declined}");
        sb.AppendLine($"- Skipped (existing URL): {doc.Summary.SkippedExisting}");
        sb.AppendLine($"- Skipped (Archived): {doc.Summary.SkippedArchived}");
        sb.AppendLine($"- Skipped (Vendor): {doc.Summary.SkippedVendor}");
        sb.AppendLine($"- Skipped (ledger cooldown/declined): {doc.Summary.SkippedCooldown}");
        sb.AppendLine($"- Remaining in subtree: {doc.Summary.RemainingInSubtree}");

        var ambiguous = doc.Items.Where(item => item.Outcome == "ambiguous").ToArray();
        if (ambiguous.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Ambiguous");
            foreach (var item in ambiguous)
            {
                sb.AppendLine();
                sb.AppendLine($"### {EscapeMarkdownText(item.DisplayLabel)} (`{EscapeCodeSpan(item.Email)}`)");
                AppendPersonContext(sb, item);
                sb.AppendLine($"- **Reason:** {EscapeMarkdownText(item.Reason)}");
                foreach (var warning in item.Warnings ?? [])
                    sb.AppendLine($"- **Warning:** {EscapeMarkdownText(warning)}");
                AppendSearchLinks(sb, item);
                foreach (var candidate in item.Candidates)
                {
                    var href = EscapeMarkdownUrl(candidate.CanonicalUrl);
                    sb.AppendLine($"  {candidate.Index}. **{EscapeMarkdownText(candidate.Name)}** — [{candidate.CanonicalUrl}]({href})");
                    if (!string.IsNullOrWhiteSpace(candidate.Headline))
                        sb.AppendLine($"     - Headline: {EscapeMarkdownText(candidate.Headline)}");
                    if (!string.IsNullOrWhiteSpace(candidate.CurrentEmployer))
                        sb.AppendLine($"     - Employer: {EscapeMarkdownText(candidate.CurrentEmployer)}");
                    if (!string.IsNullOrWhiteSpace(candidate.Location))
                        sb.AppendLine($"     - Location: {EscapeMarkdownText(candidate.Location)}");
                    sb.AppendLine($"     - Note: {EscapeMarkdownText(candidate.Note)}");
                }
            }
        }

        var noMatch = doc.Items.Where(item => item.Outcome == "no-match").ToArray();
        if (noMatch.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## No match");
            foreach (var item in noMatch)
            {
                sb.AppendLine();
                sb.AppendLine($"### {EscapeMarkdownText(item.DisplayLabel)} (`{EscapeCodeSpan(item.Email)}`)");
                AppendPersonContext(sb, item);
                sb.AppendLine($"- **Reason:** {EscapeMarkdownText(item.Reason)}");
                AppendSearchLinks(sb, item);
            }
        }

        return sb.ToString();
    }

    private static void AppendSearchLinks(StringBuilder sb, ReviewItem item)
    {
        if (string.IsNullOrWhiteSpace(item.SearchUrl)) return;
        var links = new List<string> { $"[Search LinkedIn]({EscapeMarkdownUrl(item.SearchUrl)})" };
        if (item.FallbackSearchUrls is { Count: > 0 } fallbacks)
        {
            for (var i = 0; i < fallbacks.Count; i++)
            {
                var label = fallbacks.Count == 1 ? "Broad search" : $"Fallback search {i + 1}";
                links.Add($"[{label}]({EscapeMarkdownUrl(fallbacks[i])})");
            }
        }
        sb.AppendLine($"- **Search:** {string.Join(" · ", links)}");
    }

    private static string EscapeMarkdownUrl(string url) =>
        url.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal);

    private static string EscapeCodeSpan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsControl(ch)) sb.Append(' ');
            else if (ch != '`') sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    internal static string EscapeMarkdownText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length + 8);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            switch (ch)
            {
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '\\':
                case '`':
                case '[':
                case ']':
                case '*':
                case '_':
                case '~':
                case '|':
                    sb.Append('\\').Append(ch);
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }

    private static void AppendPersonContext(StringBuilder sb, ReviewItem item)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.JobTitle)) parts.Add(EscapeMarkdownText(item.JobTitle));
        if (!string.IsNullOrWhiteSpace(item.Department)) parts.Add(EscapeMarkdownText(item.Department));
        var location = string.Join(", ", new[] { item.OfficeState, item.OfficeCountry }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(EscapeMarkdownText));
        if (location.Length > 0) parts.Add(location);
        if (!string.IsNullOrWhiteSpace(item.ExpectedEmployer)) parts.Add($"Employer: {EscapeMarkdownText(item.ExpectedEmployer)}");
        if (parts.Count > 0)
            sb.AppendLine($"- **Snapshot context:** {string.Join(" | ", parts)}");
    }
}
