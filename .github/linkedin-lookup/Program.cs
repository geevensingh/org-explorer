using System.Text.Json;
using OrgExplorer.LinkedInLookup;

try
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("Run this helper in a local Windows session.");
    if (args.Length == 0)
        throw new ArgumentException("Expected start-person, start-org, next, record-navigation, check-page, hard-stop, evaluate, confirm, decline, publish, abandon, inspect-review, or resolve.");

    object result = args[0] switch
    {
        "start-person" => RunStartPerson(args[1..]),
        "start-org" => RunStartOrg(args[1..]),
        "next" => await RunNextAsync(args[1..]),
        "record-navigation" => RunRecordNavigation(args[1..]),
        "check-page" => RunCheckPage(args[1..]),
        "hard-stop" => RunHardStop(args[1..]),
        "evaluate" => RunEvaluate(args[1..]),
        "confirm" => RunConfirm(args[1..]),
        "decline" => RunDecline(args[1..]),
        "publish" => RunPublish(args[1..]),
        "abandon" => RunAbandon(args[1..]),
        "inspect-review" => RunInspectReview(args[1..]),
        "resolve" => RunResolve(args[1..]),
        _ => throw new ArgumentException($"Unknown command '{args[0]}'.")
    };

    Console.WriteLine(JsonSerializer.Serialize(result, LinkedInLookupSession.Json));
    return 0;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException
    or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or FormatException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = error.Message }, LinkedInLookupSession.Json));
    return 1;
}

static StartRunResult RunStartPerson(string[] commandArgs)
{
    string? syncPath = null;
    string? company = null;
    string? stateRoot = null;
    string? importsRoot = null;
    var targets = new List<string>();

    for (var i = 0; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--sync":
                syncPath = RequireValue(commandArgs, ref i, "--sync");
                break;
            case "--target":
                targets.Add(RequireValue(commandArgs, ref i, "--target"));
                break;
            case "--company":
                company = RequireValue(commandArgs, ref i, "--company");
                break;
            case "--state-root":
                stateRoot = RequireValue(commandArgs, ref i, "--state-root");
                break;
            case "--imports-root":
                importsRoot = RequireValue(commandArgs, ref i, "--imports-root");
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for start-person.");
        }
    }

    if (string.IsNullOrWhiteSpace(syncPath))
        throw new ArgumentException("start-person requires --sync <path>.");
    return LinkedInLookupSession.StartPersonRun(syncPath, targets, company, stateRoot, importsRoot);
}

static StartRunResult RunStartOrg(string[] commandArgs)
{
    string? syncPath = null;
    string? rootTarget = null;
    var limit = 25;
    string? company = null;
    var includeVendors = false;
    var recheck = false;
    string? stateRoot = null;
    string? importsRoot = null;

    for (var i = 0; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--sync":
                syncPath = RequireValue(commandArgs, ref i, "--sync");
                break;
            case "--root":
                rootTarget = RequireValue(commandArgs, ref i, "--root");
                break;
            case "--limit":
                var rawLimit = RequireValue(commandArgs, ref i, "--limit");
                if (!int.TryParse(rawLimit, out limit) || limit < 1)
                    throw new ArgumentException($"Invalid --limit value '{rawLimit}'; expected a positive integer.");
                break;
            case "--company":
                company = RequireValue(commandArgs, ref i, "--company");
                break;
            case "--include-vendors":
                includeVendors = true;
                break;
            case "--recheck":
                recheck = true;
                break;
            case "--state-root":
                stateRoot = RequireValue(commandArgs, ref i, "--state-root");
                break;
            case "--imports-root":
                importsRoot = RequireValue(commandArgs, ref i, "--imports-root");
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for start-org.");
        }
    }

    if (string.IsNullOrWhiteSpace(syncPath))
        throw new ArgumentException("start-org requires --sync <path>.");
    if (string.IsNullOrWhiteSpace(rootTarget))
        throw new ArgumentException("start-org requires --root <manager>.");
    return LinkedInLookupSession.StartOrgRun(
        syncPath, rootTarget, limit, company, includeVendors, recheck, stateRoot, importsRoot);
}

static async Task<NextNavigationResult> RunNextAsync(string[] commandArgs)
{
    if (commandArgs.Length < 1)
        throw new ArgumentException("Usage: next <run-path> [--for <email>] [--wait]");
    var runPath = commandArgs[0];
    string? forEmail = null;
    var wait = false;
    for (var i = 1; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--wait":
                wait = true;
                break;
            case "--for":
                forEmail = RequireValue(commandArgs, ref i, "--for");
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for next.");
        }
    }
    using var session = LinkedInLookupSession.Open(runPath);
    return wait
        ? await session.WaitForNextNavigationAsync(forEmail)
        : session.PrepareNextNavigation(forEmail);
}

static object RunRecordNavigation(string[] commandArgs)
{
    if (commandArgs.Length < 1)
        throw new ArgumentException("Usage: record-navigation <run-path> [--account <signed-in-linkedin-identity>]");
    string? account = null;
    for (var i = 1; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--account":
                account = RequireValue(commandArgs, ref i, "--account");
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for record-navigation.");
        }
    }
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    return new { nextAllowedAt = session.RecordNavigation(account) };
}

static HardStopResult RunCheckPage(string[] commandArgs)
{
    if (commandArgs.Length < 1)
        throw new ArgumentException("Usage: check-page <run-path> [--url <url>] [--text <text> | --text-file <path>] [--status <int>]");
    var runPath = commandArgs[0];
    string? url = null;
    string? text = null;
    int? status = null;
    for (var i = 1; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--url":
                url = RequireValue(commandArgs, ref i, "--url");
                break;
            case "--text":
                text = RequireValue(commandArgs, ref i, "--text");
                break;
            case "--text-file":
                text = File.ReadAllText(RequireValue(commandArgs, ref i, "--text-file"));
                break;
            case "--status":
                var rawStatus = RequireValue(commandArgs, ref i, "--status");
                if (!int.TryParse(rawStatus, out var parsedStatus))
                    throw new ArgumentException($"Invalid HTTP status '{rawStatus}'.");
                status = parsedStatus;
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for check-page.");
        }
    }
    using var session = LinkedInLookupSession.Open(runPath);
    return session.CheckPageForHardStop(url, text, status);
}

static HardStopResult RunHardStop(string[] commandArgs)
{
    if (commandArgs.Length != 2)
        throw new ArgumentException("Usage: hard-stop <run-path> <reason>");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    return session.RecordHardStop(commandArgs[1]);
}

static CandidateEvaluationResult RunEvaluate(string[] commandArgs)
{
    if (commandArgs.Length != 3)
        throw new ArgumentException("Usage: evaluate <run-path> <email> <candidates-json-file>");
    var candidates = JsonSerializer.Deserialize<LinkedInCandidate[]>(
        File.ReadAllBytes(commandArgs[2]), LinkedInLookupSession.Json)
        ?? throw new FormatException("Candidates file must contain a JSON array.");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    return session.EvaluateCandidates(commandArgs[1], candidates);
}

static ConfirmedMatch RunConfirm(string[] commandArgs)
{
    if (commandArgs.Length != 3)
        throw new ArgumentException("Usage: confirm <run-path> <email> <url>");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    return session.ConfirmSelection(commandArgs[1], commandArgs[2]);
}

static object RunDecline(string[] commandArgs)
{
    if (commandArgs.Length != 2)
        throw new ArgumentException("Usage: decline <run-path> <email>");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    session.DeclinePerson(commandArgs[1]);
    return new { email = commandArgs[1], declined = true };
}

static PublishResult RunPublish(string[] commandArgs)
{
    if (commandArgs.Length != 1)
        throw new ArgumentException("Usage: publish <run-path>");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    return session.Publish();
}

static object RunAbandon(string[] commandArgs)
{
    if (commandArgs.Length != 1)
        throw new ArgumentException("Usage: abandon <run-path>");
    using var session = LinkedInLookupSession.Open(commandArgs[0]);
    session.Abandon();
    return new { runPath = commandArgs[0], abandoned = true };
}

static LoadedReviewResult RunInspectReview(string[] commandArgs)
{
    if (commandArgs.Length < 1)
        throw new ArgumentException("Usage: inspect-review <run-id-or-review-path> [--sync <path>] [--state-root <path>] [--imports-root <path>]");
    var options = ParseReviewOptions(commandArgs, 1, "inspect-review");
    return LinkedInReviewResolver.Load(commandArgs[0], options.SyncPath, options.StateRoot, options.ImportsRoot);
}

static ResolveReviewResult RunResolve(string[] commandArgs)
{
    if (commandArgs.Length < 2)
        throw new ArgumentException("Usage: resolve <run-id-or-review-path> <decisions-json-file> [--sync <path>] [--state-root <path>] [--imports-root <path>]");
    var options = ParseReviewOptions(commandArgs, 2, "resolve");
    var decisions = JsonSerializer.Deserialize<ReviewDecision[]>(
        File.ReadAllBytes(commandArgs[1]), LinkedInLookupSession.Json)
        ?? throw new FormatException("Decisions file must contain a JSON array.");
    return LinkedInReviewResolver.Resolve(commandArgs[0], decisions, options.SyncPath, options.StateRoot, options.ImportsRoot);
}

static ReviewCliOptions ParseReviewOptions(string[] commandArgs, int startIndex, string commandName)
{
    string? syncPath = null;
    string? stateRoot = null;
    string? importsRoot = null;
    for (var i = startIndex; i < commandArgs.Length; i++)
    {
        switch (commandArgs[i])
        {
            case "--sync":
                syncPath = RequireValue(commandArgs, ref i, "--sync");
                break;
            case "--state-root":
                stateRoot = RequireValue(commandArgs, ref i, "--state-root");
                break;
            case "--imports-root":
                importsRoot = RequireValue(commandArgs, ref i, "--imports-root");
                break;
            default:
                throw new ArgumentException($"Unknown option '{commandArgs[i]}' for {commandName}.");
        }
    }
    return new ReviewCliOptions(syncPath, stateRoot, importsRoot);
}

static string RequireValue(string[] commandArgs, ref int index, string flag)
{
    if (index + 1 >= commandArgs.Length)
        throw new ArgumentException($"Missing value after {flag}.");
    return commandArgs[++index];
}

internal sealed record ReviewCliOptions(string? SyncPath, string? StateRoot, string? ImportsRoot);
