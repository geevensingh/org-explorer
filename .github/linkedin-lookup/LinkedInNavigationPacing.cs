using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OrgExplorer.LinkedInLookup;

// One machine-wide next-allowed-navigation timestamp per signed-in LinkedIn account.
// There is no lease: a run reads the file, navigates, then records a new timestamp with
// an atomic replace. A missing, corrupt, stale or implausible file constrains nothing.
internal static class LinkedInNavigationPacing
{
    // The longest spacing a recorded navigation can impose. A timestamp further ahead than
    // this cannot have come from a correct clock, so it is ignored rather than waited on.
    internal static readonly TimeSpan MaxSpacing = TimeSpan.FromSeconds(10);

    private static readonly Regex ProfileHandle = new(@"(?:^|/)in/([^/?#\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record SharedTimestamp(DateTimeOffset? NextAllowedAt);

    private sealed record RunAccount(string? AccountKey);

    // Accepts a profile URL, an /in/<handle> path, a bare handle or a display name; the same
    // profile handle always yields the same key. Only a hash of it is stored on disk.
    internal static string? AccountKey(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity)) return null;
        var text = identity.Trim();
        var handle = ProfileHandle.Match(text);
        var normalized = handle.Success
            ? handle.Groups[1].Value
            : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToLowerInvariant())))[..32];
    }

    internal static string? ReadBoundAccountKey(string runPath)
    {
        try
        {
            return JsonSerializer.Deserialize<RunAccount>(
                File.ReadAllBytes(Path.Combine(runPath, "account.json")), LinkedInLookupSession.Json)?.AccountKey;
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            return null;
        }
    }

    internal static void BindAccount(string runPath, string accountKey) =>
        LinkedInLookupSession.WriteJsonAtomic(Path.Combine(runPath, "account.json"), new RunAccount(accountKey));

    internal static DateTimeOffset? ReadNextAllowed(string stateRoot, string accountKey, DateTimeOffset now)
    {
        try
        {
            using var stream = new FileStream(
                SharedFile(stateRoot, accountKey), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var shared = JsonSerializer.Deserialize<SharedTimestamp>(stream, LinkedInLookupSession.Json);
            return shared?.NextAllowedAt is { } next && next - now <= MaxSpacing ? next : null;
        }
        catch (Exception error) when (IsUnreadable(error))
        {
            return null;
        }
    }

    // Keeps the later of the recorded and existing timestamps so a concurrent run's longer
    // spacing is never shortened. An unwritable file only loses cross-run pacing.
    internal static DateTimeOffset Record(string stateRoot, string accountKey, DateTimeOffset nextAllowed, DateTimeOffset now)
    {
        if (ReadNextAllowed(stateRoot, accountKey, now) is { } existing && existing > nextAllowed)
            nextAllowed = existing;
        try
        {
            var file = SharedFile(stateRoot, accountKey);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            LinkedInLookupSession.WriteJsonAtomic(file, new SharedTimestamp(nextAllowed));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return nextAllowed;
    }

    private static string SharedFile(string stateRoot, string accountKey) =>
        Path.Combine(stateRoot, "pacing", accountKey + ".json");

    private static bool IsUnreadable(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException;
}
