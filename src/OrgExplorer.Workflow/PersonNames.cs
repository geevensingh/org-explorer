using System.Text;

namespace OrgExplorer.Workflow;

/// <summary>Single source for the Directory name and heading text Org explorer shows for a Person.</summary>
public static class PersonNames
{
    public static string FormatHeading(string email, string? directoryName, string? preferredName)
    {
        if (preferredName is null) return directoryName ?? email;
        var cleaned = CleanDirectoryName(directoryName);
        if (cleaned.Length == 0 || string.Equals(cleaned, preferredName.Trim(), StringComparison.OrdinalIgnoreCase))
            return preferredName;
        return $"{preferredName} ({cleaned})";
    }

    public static string CleanDirectoryName(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName)) return "";
        var stripped = new StringBuilder(directoryName.Length);
        var openIndexes = new Stack<int>();
        foreach (var ch in directoryName)
        {
            if (ch == '(')
            {
                openIndexes.Push(stripped.Length);
                stripped.Append(ch);
            }
            else if (ch == ')' && openIndexes.TryPop(out var start))
            {
                stripped.Length = start;
            }
            else
            {
                stripped.Append(ch);
            }
        }
        return CollapseWhitespace(stripped.ToString());
    }

    public static string CollapseWhitespace(string text)
    {
        var collapsed = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (collapsed.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                collapsed.Append(' ');
                pendingSpace = false;
            }
            collapsed.Append(ch);
        }
        return collapsed.ToString();
    }
}
