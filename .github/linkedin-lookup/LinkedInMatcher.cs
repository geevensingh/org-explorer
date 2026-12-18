using System.Globalization;
using System.Text;
using OrgExplorer.Workflow;

namespace OrgExplorer.LinkedInLookup;

public sealed record LinkedInCandidate(
    string Url,
    string Name,
    string? Headline,
    string? CurrentEmployer,
    string? Location,
    string? Snippet,
    string? LocationState = null,
    string? LocationCountry = null,
    IReadOnlyList<string>? MutualConnections = null,
    int? MutualConnectionCount = null,
    string? CurrentJobLocation = null,
    string? CurrentJobState = null,
    string? CurrentJobCountry = null);

public sealed record EvaluatedCandidate(
    int Index,
    string CanonicalUrl,
    string Name,
    string? Headline,
    string? CurrentEmployer,
    string? Location,
    string Note);

public sealed record CandidateEvaluationResult(
    string Email,
    string Outcome,
    string? CanonicalUrl,
    string Reason,
    bool NeedsProfileVerification,
    IReadOnlyList<EvaluatedCandidate> Candidates,
    IReadOnlyList<string>? VerificationUrls = null,
    IReadOnlyList<string>? Warnings = null,
    int? RemainingSearches = null);

internal static class LinkedInMatcher
{
    private static readonly Dictionary<string, string[]> NicknameGroups = BuildNicknameMap(
    [
        ["robert", "rob", "bob", "bobby", "robbie"],
        ["william", "will", "bill", "billy", "liam"],
        ["michael", "mike", "mikey", "mick"],
        ["david", "dave", "davey"],
        ["christopher", "chris", "topher"],
        ["alexander", "alex", "xander"],
        ["alexandra", "alex", "lexi", "sandra"],
        ["daniel", "dan", "danny"],
        ["matthew", "matt", "matty"],
        ["james", "jim", "jimmy", "jamie"],
        ["thomas", "tom", "tommy"],
        ["joseph", "joe", "joey"],
        ["jennifer", "jen", "jenny"],
        ["katherine", "catherine", "kathryn", "kate", "katie", "kathy", "cathy", "kat"],
        ["elizabeth", "liz", "beth", "lizzie", "eliza", "betsy"],
        ["samuel", "sam", "sammy"],
        ["samantha", "sam", "sammy"],
        ["benjamin", "ben", "benny"],
        ["nicholas", "nick", "nicky"],
        ["steven", "stephen", "steve"],
        ["andrew", "andy", "drew"],
        ["gregory", "greg"],
        ["jeffrey", "jeff"],
        ["geoffrey", "geoff"],
        ["jonathan", "jon"],
        ["john", "johnny"],
        ["kenneth", "ken", "kenny"],
        ["timothy", "tim", "timmy"],
        ["anthony", "tony"],
        ["zachary", "zach", "zack"],
        ["patrick", "pat"],
        ["patricia", "pat", "patty", "trish"],
        ["edward", "ed", "eddie", "ted", "ned"],
        ["theodore", "ted", "teddy", "theo"],
        ["charles", "charlie", "chuck"],
        ["margaret", "meg", "maggie", "peggy"],
        ["megan", "meg"],
        ["susan", "sue", "susie", "suzy"],
        ["rebecca", "becky", "becca"],
        ["victoria", "vicky", "tori"],
        ["abigail", "abby"],
        ["amanda", "mandy"],
        ["stephanie", "steph"],
        ["nicole", "nicky", "nikki"],
        ["deborah", "debra", "deb", "debbie"],
        ["gabriel", "gabe"],
        ["joshua", "josh"],
        ["nathaniel", "nathan", "nate"],
        ["peter", "pete"],
        ["philip", "phillip", "phil"],
        ["richard", "rich", "rick", "dick"],
        ["priyanka", "priya"]
    ]);

    private static readonly Dictionary<string, string[]> RoleSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pm"] = ["product", "program", "project", "manager"],
        ["product"] = ["pm"],
        ["program"] = ["pm"],
        ["swe"] = ["software", "engineer", "developer"],
        ["sde"] = ["software", "design", "engineer", "developer"],
        ["engineer"] = ["swe", "sde", "developer", "engineering"],
        ["developer"] = ["engineer", "swe", "sde"],
        ["em"] = ["engineering", "manager"],
        ["vp"] = ["vice", "president"],
        ["sr"] = ["senior"],
        ["senior"] = ["sr"],
        ["mgr"] = ["manager"],
        ["manager"] = ["mgr", "lead", "director"],
        ["director"] = ["dir", "manager"],
        ["architect"] = ["architecture", "principal", "engineer"],
        ["designer"] = ["design", "ux", "ui"]
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "at", "of", "the", "and", "for", "in", "on", "to", "a", "an", "or", "with", "i", "ii", "iii", "iv", "v"
    };

    private static readonly Dictionary<string, string> UsStateByCode = new(StringComparer.Ordinal)
    {
        ["al"] = "alabama", ["ak"] = "alaska", ["az"] = "arizona", ["ar"] = "arkansas",
        ["ca"] = "california", ["co"] = "colorado", ["ct"] = "connecticut", ["de"] = "delaware",
        ["dc"] = "district of columbia", ["fl"] = "florida", ["ga"] = "georgia", ["hi"] = "hawaii",
        ["id"] = "idaho", ["il"] = "illinois", ["in"] = "indiana", ["ia"] = "iowa",
        ["ks"] = "kansas", ["ky"] = "kentucky", ["la"] = "louisiana", ["me"] = "maine",
        ["md"] = "maryland", ["ma"] = "massachusetts", ["mi"] = "michigan", ["mn"] = "minnesota",
        ["ms"] = "mississippi", ["mo"] = "missouri", ["mt"] = "montana", ["ne"] = "nebraska",
        ["nv"] = "nevada", ["nh"] = "new hampshire", ["nj"] = "new jersey", ["nm"] = "new mexico",
        ["ny"] = "new york", ["nc"] = "north carolina", ["nd"] = "north dakota", ["oh"] = "ohio",
        ["ok"] = "oklahoma", ["or"] = "oregon", ["pa"] = "pennsylvania", ["ri"] = "rhode island",
        ["sc"] = "south carolina", ["sd"] = "south dakota", ["tn"] = "tennessee", ["tx"] = "texas",
        ["ut"] = "utah", ["vt"] = "vermont", ["va"] = "virginia", ["wa"] = "washington",
        ["wv"] = "west virginia", ["wi"] = "wisconsin", ["wy"] = "wyoming"
    };

    private static readonly HashSet<string> UsStateNames =
        new(UsStateByCode.Values, StringComparer.Ordinal);

    // US state names that are also country names; they need explicit country evidence.
    private static readonly HashSet<string> AmbiguousPlaceNames = new(StringComparer.Ordinal) { "georgia" };

    private static readonly Dictionary<string, string> CountryAliases = new(StringComparer.Ordinal)
    {
        ["us"] = "united states",
        ["usa"] = "united states",
        ["u s"] = "united states",
        ["u s a"] = "united states",
        ["united states"] = "united states",
        ["united states of america"] = "united states",
        ["uk"] = "united kingdom",
        ["u k"] = "united kingdom",
        ["great britain"] = "united kingdom",
        ["england"] = "united kingdom",
        ["scotland"] = "united kingdom",
        ["wales"] = "united kingdom",
        ["united kingdom"] = "united kingdom"
    };

    public static CandidateEvaluationResult Evaluate(
        TargetPerson target,
        IReadOnlyList<LinkedInCandidate> rawCandidates,
        IReadOnlyDictionary<string, string> ownedUrls,
        IReadOnlySet<string>? workspaceColleagueNames = null)
    {
        var deduplicated = new List<(string CanonicalUrl, LinkedInCandidate Candidate)>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in rawCandidates)
        {
            if (candidate is null || !LinkedInUrl.TryCanonicalize(candidate.Url, out var canonical, out _))
                continue;
            if (seenUrls.Add(canonical))
                deduplicated.Add((canonical, candidate));
        }

        if (deduplicated.Count == 0)
            return new(target.Email, "no-match", null, "No valid LinkedIn /in/<handle> candidates were found.", false, []);

        // Every candidate returned for review reports a URL that another Person owns in the snapshot or this run.
        IReadOnlyList<string>? CollisionWarnings(IEnumerable<(string CanonicalUrl, LinkedInCandidate Candidate)> items)
        {
            var warnings = items
                .Where(item => ownedUrls.TryGetValue(item.CanonicalUrl, out var owner) &&
                               !string.Equals(owner, target.Email, StringComparison.OrdinalIgnoreCase))
                .Select(item => $"Duplicate URL: {item.CanonicalUrl} is already assigned to {ownedUrls[item.CanonicalUrl]} in the Workspace snapshot or earlier in this run.")
                .ToArray();
            return warnings.Length == 0 ? null : Array.AsReadOnly(warnings);
        }

        var classified = deduplicated
            .Select(item => (Item: item, Kind: ClassifyTargetName(target, item.Candidate.Name)))
            .ToList();
        var nameMatches = classified.Where(entry => entry.Kind == NameMatch.Match).Select(entry => entry.Item).ToList();
        if (nameMatches.Count == 0)
        {
            // A preferred-name match whose middle name conflicts with the Directory name is kept for review, never staged.
            var middleConflicts = classified
                .Where(entry => entry.Kind == NameMatch.MiddleNameConflict &&
                                MatchesEmployer(target.ExpectedEmployer, entry.Item.Candidate))
                .Select(entry => entry.Item)
                .ToList();
            if (middleConflicts.Count > 0)
            {
                var options = ToEvaluated(middleConflicts,
                    "Name and employer matched, but the middle name conflicts with the Directory name (verify this is the same Person).");
                return new(target.Email, "ambiguous", null,
                    "First and last name and employer matched, but the middle name conflicts with the Directory name; candidate(s) kept for manual review.",
                    false, options, Warnings: CollisionWarnings(middleConflicts));
            }

            var surnameFallbacks = FindSurnameFallbackCandidates(target, deduplicated);
            if (surnameFallbacks.Count > 0)
            {
                var options = ToEvaluated(surnameFallbacks,
                    "Last name, employer, and location matched, but first name differed (verify spelling or alternate given name).");
                return new(target.Email, "ambiguous", null,
                    "No exact first-name match found, but candidate(s) matched last name, employer, and location for manual review.",
                    false, options, Warnings: CollisionWarnings(surnameFallbacks));
            }
            return new(target.Email, "no-match", null, "No candidate matched the Person's Directory name or Preferred name.", false, []);
        }

        var plausible = nameMatches.Where(item => MatchesEmployer(target.ExpectedEmployer, item.Candidate)).ToList();
        if (plausible.Count == 0)
        {
            var options = ToEvaluated(nameMatches, "Name matched, but current employer was not corroborated.");
            var verify = nameMatches.Count == 1 ? Array.AsReadOnly(new[] { nameMatches[0].CanonicalUrl }) : null;
            return new(target.Email, "ambiguous", null,
                $"Name matched {nameMatches.Count} candidate(s), but employer '{target.ExpectedEmployer ?? "(unspecified)"}' was not corroborated.",
                nameMatches.Count == 1, options, verify, CollisionWarnings(nameMatches));
        }

        string? narrowedNote = null;
        if (plausible.Count > 1)
        {
            var narrowed = TrySelectBestCandidate(target, plausible, workspaceColleagueNames);
            if (narrowed is null)
            {
                var verifyUrls = SelectVerificationUrls(plausible, workspaceColleagueNames);
                var options = ToEvaluated(plausible, "Matched name and employer; multiple plausible candidates.");
                return new(target.Email, "ambiguous", null,
                    $"Multiple plausible candidates ({plausible.Count}) matched name and employer '{target.ExpectedEmployer}'.",
                    verifyUrls.Length > 0, options, verifyUrls.Length > 0 ? Array.AsReadOnly(verifyUrls) : null,
                    CollisionWarnings(plausible));
            }
            plausible = [narrowed.Value.Winner];
            narrowedNote = narrowed.Value.Note;
        }

        var sole = plausible[0];
        if (CollisionWarnings(plausible) is { } soleWarnings)
        {
            var owner = ownedUrls[sole.CanonicalUrl];
            var options = ToEvaluated(plausible, $"Duplicate URL collision with {owner}.");
            return new(target.Email, "ambiguous", null,
                $"Canonical URL {sole.CanonicalUrl} is already assigned to {owner}.",
                false, options, Warnings: soleWarnings);
        }

        var geo = AssessGeography(target, sole.Candidate);
        if (geo.Kind == GeoMatchKind.CountryConflict)
        {
            var options = ToEvaluated(plausible,
                $"Location country conflict (candidate: {geo.CandidateCountry}, snapshot: {geo.TargetCountry}).");
            return new(target.Email, "ambiguous", null,
                $"Location country conflict: candidate is in '{geo.CandidateCountry}', snapshot has '{geo.TargetCountry}'; open profile to verify or confirm inline.",
                true, options, Array.AsReadOnly(new[] { sole.CanonicalUrl }));
        }

        if ((!string.IsNullOrWhiteSpace(target.OfficeState) || !string.IsNullOrWhiteSpace(target.OfficeCountry)) &&
            HasAmbiguousPlace(sole.Candidate))
        {
            var options = ToEvaluated(plausible, "Location uses an ambiguous place name with no explicit country evidence.");
            return new(target.Email, "ambiguous", null,
                "Candidate location uses an ambiguous place name (for example Georgia the country versus the US state) without explicit country evidence; open profile to verify or confirm inline.",
                true, options, Array.AsReadOnly(new[] { sole.CanonicalUrl }));
        }

        var mutuals = AssessMutuals(sole.Candidate, workspaceColleagueNames);
        var hasSnapshotSecondary = HasSecondarySignals(target);
        var secondaryNotes = GetSecondaryCorroboration(target, sole.Candidate, geo, mutuals);
        if (narrowedNote is not null)
        {
            if (narrowedNote.StartsWith("location", StringComparison.Ordinal) ||
                narrowedNote.StartsWith("current-job location", StringComparison.Ordinal))
            {
                secondaryNotes.Remove("location");
                secondaryNotes.Remove("current-job location");
            }
            if (narrowedNote.StartsWith("role/title", StringComparison.Ordinal)) secondaryNotes.Remove("role/title");
            if (narrowedNote.StartsWith("mutual", StringComparison.Ordinal))
                secondaryNotes.RemoveAll(note => note.StartsWith("mutual", StringComparison.Ordinal));
            secondaryNotes.Add(narrowedNote);
        }
        if (hasSnapshotSecondary && secondaryNotes.Count == 0)
        {
            var options = ToEvaluated(plausible, "Matched name and employer; role, department, or location needs verification.");
            return new(target.Email, "ambiguous", null,
                "Unique name and employer match lacked secondary role, department, or location corroboration; open profile to verify or confirm inline.",
                true, options, Array.AsReadOnly(new[] { sole.CanonicalUrl }));
        }

        if (geo.Kind == GeoMatchKind.CountryWithDifferentState)
            secondaryNotes.Add($"country (state differs: {geo.CandidateState} vs {geo.TargetState})");

        var corroboration = secondaryNotes.Count > 0
            ? string.Join(", ", secondaryNotes)
            : "unique name and employer match (no additional snapshot role/location fields)";
        var matchedOption = ToEvaluated(plausible, $"High-confidence match ({corroboration}).");
        return new(target.Email, "matched", sole.CanonicalUrl,
            $"High-confidence match: unique name and employer '{target.ExpectedEmployer}' corroborated by {corroboration}.",
            false, matchedOption);
    }

    private static IReadOnlyList<EvaluatedCandidate> ToEvaluated(
        List<(string CanonicalUrl, LinkedInCandidate Candidate)> items, string note) =>
        Array.AsReadOnly(items.Select((item, index) => new EvaluatedCandidate(
            index + 1,
            item.CanonicalUrl,
            item.Candidate.Name,
            item.Candidate.Headline,
            item.Candidate.CurrentEmployer,
            item.Candidate.Location,
            note)).ToArray());

    private enum NameMatch { None, Match, MiddleNameConflict }

    private static NameMatch ClassifyTargetName(TargetPerson target, string candidateName)
    {
        var variants = ExtractCandidateNameVariants(candidateName);
        if (variants.Count == 0) return NameMatch.None;

        var cleanedDirectory = PersonNames.CleanDirectoryName(target.DirectoryName);
        var dirTokens = TokenizeName(cleanedDirectory);
        if (dirTokens.Length >= 2 && variants.Any(v => CompareNames(dirTokens, v, allowNickname: true) == NameMatch.Match))
            return NameMatch.Match;

        var prefTokens = TokenizeName(target.PreferredName);
        if (prefTokens.Length >= 2)
        {
            // A preferred "First Last" must not discard the directory's middle names when comparing with a candidate.
            var directoryMiddle = dirTokens.Length > 2 ? dirTokens[1..^1] : [];
            var results = variants.Select(v => CompareNames(prefTokens, v, allowNickname: false, directoryMiddle)).ToList();
            if (results.Contains(NameMatch.Match)) return NameMatch.Match;
            return results.Contains(NameMatch.MiddleNameConflict) ? NameMatch.MiddleNameConflict : NameMatch.None;
        }
        if (prefTokens.Length == 1 && dirTokens.Length >= 2)
        {
            string[] combined = [prefTokens[0], .. dirTokens[1..]];
            return variants.Any(v => CompareNames(combined, v, allowNickname: false) == NameMatch.Match)
                ? NameMatch.Match
                : NameMatch.None;
        }

        return NameMatch.None;
    }

    private static List<string[]> ExtractCandidateNameVariants(string candidateName)
    {
        var variants = new List<string[]>();
        if (string.IsNullOrWhiteSpace(candidateName)) return variants;

        AddNameVariantsFromSegment(candidateName, variants);
        // Also strip trailing credential suffixes after the first comma (e.g., "Priyanka Rao, PhD, PMP" -> "Priyanka Rao").
        var commaIndex = candidateName.IndexOf(',');
        if (commaIndex > 0)
            AddNameVariantsFromSegment(candidateName[..commaIndex], variants);
        return variants;
    }

    private static void AddNameVariantsFromSegment(string segment, List<string[]> variants)
    {
        var rawTokens = TokenizeName(segment);
        if (rawTokens.Length >= 2) variants.Add(rawTokens);

        var cleaned = PersonNames.CleanDirectoryName(segment);
        var cleanedTokens = TokenizeName(cleaned);
        if (cleanedTokens.Length >= 2) variants.Add(cleanedTokens);

        // Extract parenthetical aliases (e.g. "Mei (Grace) Lin" -> "Grace Lin").
        if (segment.Contains('('))
        {
            var depth = 0;
            var start = -1;
            for (var i = 0; i < segment.Length; i++)
            {
                if (segment[i] == '(')
                {
                    if (depth++ == 0) start = i + 1;
                }
                else if (segment[i] == ')' && depth > 0)
                {
                    if (--depth == 0 && start >= 0)
                    {
                        var aliasTokens = TokenizeName(segment[start..i]);
                        if (aliasTokens.Length >= 2)
                            variants.Add(aliasTokens);
                        else if (aliasTokens.Length == 1 && cleanedTokens.Length >= 2 && i < segment.LastIndexOf(' '))
                            variants.Add([aliasTokens[0], cleanedTokens[^1]]);
                        start = -1;
                    }
                }
            }
        }
    }

    private static NameMatch CompareNames(
        string[] reference, string[] candidate, bool allowNickname, string[]? alsoMiddle = null)
    {
        var firstMatches = allowNickname
            ? FirstNamesMatch(reference[0], candidate[0])
            : string.Equals(reference[0], candidate[0], StringComparison.Ordinal);
        if (!firstMatches)
            return NameMatch.None;

        // Support two-surname LinkedIn profiles (e.g. "Mateo Vargas Silva" for directory "Mateo Vargas").
        if (reference.Length == 2 && candidate.Length == 3 &&
            string.Equals(reference[1], candidate[1], StringComparison.Ordinal))
            return NameMatch.Match;

        // Last name must match cleanly.
        if (!string.Equals(reference[^1], candidate[^1], StringComparison.Ordinal))
            return NameMatch.None;

        // Overlapping candidate middle names must agree with the reference's own middle tokens and with any
        // additional (directory) middle names, so a preferred initial cannot hide a conflicting full directory name.
        var candMiddle = candidate.Length > 2 ? candidate[1..^1] : [];
        var refMiddle = reference.Length > 2 ? reference[1..^1] : [];
        return MiddleNamesCompatible(refMiddle, candMiddle) && MiddleNamesCompatible(alsoMiddle ?? [], candMiddle)
            ? NameMatch.Match
            : NameMatch.MiddleNameConflict;
    }

    // All overlapping middle tokens must match identically, or via a single-character initial; omitted middle tokens are allowed.
    private static bool MiddleNamesCompatible(string[] referenceMiddle, string[] candidateMiddle)
    {
        var overlap = Math.Min(referenceMiddle.Length, candidateMiddle.Length);
        for (var i = 0; i < overlap; i++)
        {
            var refMid = referenceMiddle[i];
            var candMid = candidateMiddle[i];
            var initialMatch = (refMid.Length == 1 || candMid.Length == 1) && refMid[0] == candMid[0];
            if (refMid != candMid && !initialMatch)
                return false;
        }
        return true;
    }

    private static List<(string CanonicalUrl, LinkedInCandidate Candidate)> FindSurnameFallbackCandidates(
        TargetPerson target,
        List<(string CanonicalUrl, LinkedInCandidate Candidate)> candidates)
    {
        var dirTokens = TokenizeName(PersonNames.CleanDirectoryName(target.DirectoryName));
        var prefTokens = TokenizeName(target.PreferredName);
        var reference = dirTokens.Length >= 2 ? dirTokens : (prefTokens.Length >= 2 ? prefTokens : []);
        if (reference.Length < 2) return [];

        var targetFirst = reference[0];
        var targetLast = reference[^1];
        var hasTargetState = !string.IsNullOrWhiteSpace(target.OfficeState);
        var hasTargetCountry = !string.IsNullOrWhiteSpace(target.OfficeCountry);

        var matches = new List<(string CanonicalUrl, LinkedInCandidate Candidate)>();
        foreach (var item in candidates)
        {
            if (!MatchesEmployer(target.ExpectedEmployer, item.Candidate)) continue;
            var candTokens = TokenizeName(PersonNames.CleanDirectoryName(item.Candidate.Name));
            if (candTokens.Length < 2) continue;

            // Surface close alternate first-name spellings (e.g. transliterations <= 2 edits apart sharing first initial),
            // never colliding distinct known given names (e.g. Samuel vs Samantha) or same-first-name middle-name conflicts.
            if (!IsCloseAlternateGivenName(targetFirst, candTokens[0]))
                continue;

            var lastMatches = string.Equals(candTokens[^1], targetLast, StringComparison.Ordinal) ||
                (candTokens.Length == 3 && string.Equals(candTokens[1], targetLast, StringComparison.Ordinal));
            if (!lastMatches) continue;

            var geo = AssessGeography(target, item.Candidate);
            var geoAgrees = hasTargetState
                ? geo.Kind == GeoMatchKind.ExactState
                : !hasTargetCountry || geo.Kind == GeoMatchKind.CountryOnly;
            if (!geoAgrees) continue;

            matches.Add(item);
        }
        return matches;
    }

    private static bool IsCloseAlternateGivenName(string targetFirst, string candidateFirst)
    {
        if (targetFirst.Length < 3 || candidateFirst.Length < 3) return false;
        if (string.Equals(targetFirst, candidateFirst, StringComparison.Ordinal)) return false;
        if (targetFirst[0] != candidateFirst[0]) return false;
        if (NicknameGroups.ContainsKey(targetFirst) && NicknameGroups.ContainsKey(candidateFirst)) return false;
        return LevenshteinDistance(targetFirst, candidateFirst) <= 2;
    }

    private static int LevenshteinDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) previous[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    private static bool FirstNamesMatch(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        if (NicknameGroups.TryGetValue(left, out var aliases) && aliases.Contains(right, StringComparer.Ordinal))
            return true;
        return false;
    }

    private static bool MatchesEmployer(string? expectedEmployer, LinkedInCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(expectedEmployer)) return false;
        var expected = NormalizeText(expectedEmployer);
        if (expected.Length == 0) return false;
        if (!string.IsNullOrWhiteSpace(candidate.CurrentEmployer))
            return ContainsCurrentEmployerPhrase(candidate.CurrentEmployer, expected, requirePositiveEmployment: false, requireCurrentPrefix: false);
        return ContainsCurrentEmployerPhrase(candidate.Headline, expected, requirePositiveEmployment: true, requireCurrentPrefix: false) ||
               ContainsCurrentEmployerPhrase(candidate.Snippet, expected, requirePositiveEmployment: true, requireCurrentPrefix: true);
    }

    private static readonly string[] PastEmployerMarkers =
        ["ex", "former", "formerly", "past", "previously", "alumni", "alumnus", "alumna", "alum", "retired"];
    private static readonly string[] NonCurrentContextMarkers = ["experience", "certified"];
    private static readonly string[] CurrentEmployerResetMarkers = ["current", "currently", "now"];
    private static readonly string[] EmploymentPrepositions = ["at", "en", "with", "for"];
    private static readonly string[] StrongEmploymentPrepositions = ["at", "en"];
    private static readonly string[] LegalEntitySuffixes =
        ["inc", "incorporated", "corp", "corporation", "llc", "ltd", "limited", "gmbh", "plc", "co", "company"];
    private static readonly string[] PastQualifierFillers = ["employee", "employer", "role", "position", "contractor", "staff", "member", "intern"];
    private static readonly string[] OngoingMarkers = ["present", "current", "now", "today", "ongoing"];
    private static readonly string[] MonthNames =
    [
        "jan", "january", "feb", "february", "mar", "march", "apr", "april", "may", "jun", "june",
        "jul", "july", "aug", "august", "sep", "sept", "september", "oct", "october", "nov", "november",
        "dec", "december"
    ];

    private static bool ContainsCurrentEmployerPhrase(
        string? rawText, string normalizedExpected, bool requirePositiveEmployment, bool requireCurrentPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        var needleTokens = TrimLegalEntitySuffixes(normalizedExpected.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // Split on clause separators (preserving parenthetical date ranges in-clause) so past/alumni/historical mentions never corroborate current employment.
        var clauses = rawText.Split(['|', ';', ',', '/', '\r', '\n', '•', '·'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var clause in clauses)
        {
            var expanded = clause.Replace("@", " at ", StringComparison.Ordinal);
            var tokens = TokenizeWithEnds(expanded);
            if (tokens.Count == 0) continue;
            if (requireCurrentPrefix && !string.Equals(tokens[0].Text, "current", StringComparison.Ordinal))
                continue;
            if (HasHistoricalDateRange(clause))
                continue;
            if (tokens.Any(t => NonCurrentContextMarkers.Contains(t.Text, StringComparer.Ordinal)))
                continue;
            if (HasNonPastOccurrence(expanded, tokens, needleTokens, requirePositiveEmployment))
                return true;
        }
        return false;
    }

    private readonly record struct ClauseToken(string Text, int End);

    private static string[] TrimLegalEntitySuffixes(string[] nameTokens)
    {
        var length = nameTokens.Length;
        while (length > 1 && LegalEntitySuffixes.Contains(nameTokens[length - 1], StringComparer.Ordinal))
            length--;
        return nameTokens[..length];
    }

    // Same token boundaries as NormalizeText, keeping each token's end offset in the raw text.
    private static List<ClauseToken> TokenizeWithEnds(string text)
    {
        var tokens = new List<ClauseToken>();
        var builder = new StringBuilder();
        var end = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                if (builder.Length > 0) end = i + 1;
            }
            else if (char.IsLetterOrDigit(ch))
            {
                foreach (var part in ch.ToString().Normalize(NormalizationForm.FormD))
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(part) != UnicodeCategory.NonSpacingMark)
                        builder.Append(char.ToLowerInvariant(part));
                }
                end = i + 1;
            }
            else if (builder.Length > 0)
            {
                tokens.Add(new(builder.ToString(), end));
                builder.Clear();
            }
        }
        if (builder.Length > 0) tokens.Add(new(builder.ToString(), end));
        return tokens;
    }

    private static bool HasNonPastOccurrence(
        string rawClause, List<ClauseToken> tokens, string[] needle, bool requirePositiveEmployment)
    {
        var haystack = tokens.Select(token => token.Text).ToArray();
        // Reject alumni/retired markers anywhere in the clause (including trailing "Contoso alumni").
        if (haystack.Any(t => t is "alumni" or "alumnus" or "alumna" or "alum" or "retired"))
            return false;

        var inPastContext = false;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (PastEmployerMarkers.Contains(haystack[i], StringComparer.Ordinal))
            {
                inPastContext = true;
                continue;
            }
            if (CurrentEmployerResetMarkers.Contains(haystack[i], StringComparer.Ordinal))
            {
                inPastContext = false;
                continue;
            }

            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (!match || inPastContext) continue;

            // The employer must be the whole name: it starts the employer span (see StartsEmployerSpan)
            // and nothing but qualifiers follows it.
            var precededByPreposition = i > 0 && EmploymentPrepositions.Contains(haystack[i - 1], StringComparer.Ordinal);
            if (!StartsEmployerSpan(haystack, i, wholeValue: !requirePositiveEmployment)) continue;
            // A trailing legal-entity suffix ("Inc.", "Corporation") is part of the same employer name.
            var nameEnd = i + needle.Length;
            while (nameEnd < haystack.Length && LegalEntitySuffixes.Contains(haystack[nameEnd], StringComparer.Ordinal))
                nameEnd++;
            var tail = AnalyzeEmployerTail(rawClause[tokens[nameEnd - 1].End..]);
            if (!tail.EndsName || tail.IsPast) continue;

            if (!requirePositiveEmployment)
                return true;

            // When CurrentEmployer is absent, require positive employment framing: exact clause match,
            // a leading preposition ("at/@/en/with/for <employer>"), or an explicit "current" clause prefix.
            var exactClause = i == 0 && nameEnd == haystack.Length;
            var currentPrefixed = string.Equals(haystack[0], "current", StringComparison.Ordinal);
            if (exactClause || precededByPreposition || currentPrefixed)
                return true;
        }
        return false;
    }

    // The employer span starts the clause or follows the preposition that introduces it: the first "at"/"en"
    // before the occurrence, else the first "with"/"for". A preposition inside a longer employer name
    // ("Foundation for Northwind") therefore never starts a suffix that passes as the employer, while a title
    // with its own preposition ("Lead for Azure at Northwind") still ends at the employer. A CurrentEmployer
    // value is the employer name itself, so only a leading "current"/"now" marker or preposition may precede it.
    private static bool StartsEmployerSpan(string[] haystack, int index, bool wholeValue)
    {
        if (index == 0) return true;
        var before = haystack.Take(index).ToArray();
        if (wholeValue)
        {
            return before.All(token => CurrentEmployerResetMarkers.Contains(token, StringComparer.Ordinal) ||
                                       EmploymentPrepositions.Contains(token, StringComparer.Ordinal));
        }
        if (CurrentEmployerResetMarkers.Contains(before[^1], StringComparer.Ordinal)) return true;

        var introducer = Array.FindIndex(before, token => StrongEmploymentPrepositions.Contains(token, StringComparer.Ordinal));
        if (introducer < 0)
            introducer = Array.FindIndex(before, token => EmploymentPrepositions.Contains(token, StringComparer.Ordinal));
        return introducer == index - 1;
    }

    // After the employer phrase only punctuation and qualifiers (parenthetical groups, date ranges) may
    // remain, so "Northwind High School" is never mistaken for "Northwind". A closed date range or a
    // former-employment qualifier such as "(former)" marks this occurrence as past employment.
    private static (bool EndsName, bool IsPast) AnalyzeEmployerTail(string tail)
    {
        var lower = tail.ToLowerInvariant();
        var isPast = false;
        var position = 0;
        while (position < tail.Length)
        {
            if (tail[position] == '(')
            {
                var close = FindClosingParenthesis(tail, position);
                if (IsPastQualifier(tail[(position + 1)..close])) isPast = true;
                position = close + 1;
            }
            else if (TryParseDateRange(lower, position, out var rangeEnd, out var closed))
            {
                if (closed) isPast = true;
                position = rangeEnd;
            }
            else if (char.IsLetterOrDigit(tail[position]))
            {
                return (false, isPast);
            }
            else
            {
                position++;
            }
        }
        return (true, isPast);
    }

    private static int FindClosingParenthesis(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return text.Length;
    }

    private static bool IsPastQualifier(string content)
    {
        var words = TokenizeWithEnds(content).Select(token => token.Text).ToArray();
        // "(former)" or "(ex-employee)", but not "(formerly Fabrikam)", which describes a renamed employer.
        if (words.Any(word => PastEmployerMarkers.Contains(word, StringComparer.Ordinal)) &&
            words.All(word => PastEmployerMarkers.Contains(word, StringComparer.Ordinal) ||
                              PastQualifierFillers.Contains(word, StringComparer.Ordinal)))
            return true;
        return ContainsClosedDateRange(content);
    }

    private static bool HasHistoricalDateRange(string rawClause)
    {
        var lower = rawClause.ToLowerInvariant();
        if (lower.Contains("present", StringComparison.Ordinal) || lower.Contains("current", StringComparison.Ordinal))
            return false;
        return ContainsClosedDateRange(rawClause);
    }

    private static bool ContainsClosedDateRange(string text)
    {
        var lower = text.ToLowerInvariant();
        for (var i = 0; i < lower.Length; i++)
        {
            if (TryParseDateRange(lower, i, out _, out var closed) && closed)
                return true;
        }
        return false;
    }

    // Parses "[Mon ]YYYY - [Mon ]YYYY" or "... - Present" (separator "-", "–", "—" or "to") in lowercase text.
    private static bool TryParseDateRange(string lower, int start, out int end, out bool closed)
    {
        end = start;
        closed = false;
        if (start > 0 && char.IsLetterOrDigit(lower[start - 1])) return false;
        if (!TryParseMonthYear(lower, start, out var position)) return false;

        position = SkipWhitespace(lower, position);
        if (position < lower.Length && lower[position] is '-' or '–' or '—')
            position++;
        else if (string.CompareOrdinal(lower, position, "to ", 0, 3) == 0)
            position += 2;
        else
            return false;
        position = SkipWhitespace(lower, position);

        if (TryParseMonthYear(lower, position, out var endPosition))
        {
            end = endPosition;
            closed = true;
            return true;
        }

        var wordEnd = position;
        while (wordEnd < lower.Length && char.IsLetter(lower[wordEnd])) wordEnd++;
        if (!OngoingMarkers.Contains(lower[position..wordEnd], StringComparer.Ordinal)) return false;
        end = wordEnd;
        return true;
    }

    private static bool TryParseMonthYear(string lower, int start, out int end)
    {
        end = start;
        var position = start;
        var wordEnd = position;
        while (wordEnd < lower.Length && char.IsLetter(lower[wordEnd])) wordEnd++;
        if (wordEnd > position && MonthNames.Contains(lower[position..wordEnd], StringComparer.Ordinal))
        {
            position = wordEnd;
            if (position < lower.Length && lower[position] == '.') position++;
            position = SkipWhitespace(lower, position);
        }
        else if (wordEnd > position)
        {
            return false;
        }

        if (!IsFourDigitYear(lower, position)) return false;
        end = position + 4;
        return true;
    }

    private static int SkipWhitespace(string text, int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        return position;
    }

    private static bool IsFourDigitYear(string text, int start) =>
        start >= 0 && start + 4 <= text.Length &&
        (start == 0 || !char.IsDigit(text[start - 1])) &&
        (start + 4 == text.Length || !char.IsDigit(text[start + 4])) &&
        ((text[start] == '1' && text[start + 1] == '9') || (text[start] == '2' && text[start + 1] == '0')) &&
        char.IsDigit(text[start + 2]) && char.IsDigit(text[start + 3]);

    private static bool HasSecondarySignals(TargetPerson target) =>
        !string.IsNullOrWhiteSpace(target.JobTitle) ||
        !string.IsNullOrWhiteSpace(target.Department) ||
        !string.IsNullOrWhiteSpace(target.OfficeState) ||
        !string.IsNullOrWhiteSpace(target.OfficeCountry);

    private enum GeoMatchKind
    {
        CountryConflict,
        CountryWithDifferentState,
        Unknown,
        CountryWithUnknownState,
        CountryOnly,
        ExactState
    }

    private readonly record struct GeoAssessment(
        GeoMatchKind Kind,
        string? CandidateState,
        string? TargetState,
        string? CandidateCountry,
        string? TargetCountry,
        bool UsedCurrentJobLocation);

    private readonly record struct MutualAssessment(
        string[] WorkspaceMutualNames,
        int TotalMutualCount);

    private static MutualAssessment AssessMutuals(
        LinkedInCandidate candidate, IReadOnlySet<string>? workspaceColleagueNames)
    {
        var named = candidate.MutualConnections ?? [];
        var workspaceMatches = new List<string>();
        if (workspaceColleagueNames is { Count: > 0 } && named.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawName in named)
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                // Strip credential suffixes like ", MBA" or ", PMP" before comparing to Workspace names.
                var beforeComma = rawName.Split(',', 2)[0];
                var normalized = NormalizeText(PersonNames.CleanDirectoryName(beforeComma));
                if (normalized.Length > 0 && workspaceColleagueNames.Contains(normalized) && seen.Add(normalized))
                    workspaceMatches.Add(beforeComma.Trim());
            }
        }
        var total = Math.Max(candidate.MutualConnectionCount ?? 0, named.Count);
        return new(workspaceMatches.ToArray(), total);
    }

    private static List<string> GetSecondaryCorroboration(
        TargetPerson target, LinkedInCandidate candidate, GeoAssessment geo, MutualAssessment mutuals)
    {
        var matches = new List<string>();
        var (titleOverlap, departmentOverlap) = CountRoleOverlap(target, candidate);
        if (titleOverlap > 0) matches.Add("role/title");
        if (departmentOverlap > 0) matches.Add("department");
        if (geo.Kind is GeoMatchKind.ExactState or GeoMatchKind.CountryOnly)
            matches.Add(geo.UsedCurrentJobLocation ? "current-job location" : "location");
        else if (geo.Kind == GeoMatchKind.CountryWithUnknownState)
            matches.Add("country");
        if (mutuals.WorkspaceMutualNames.Length > 0)
            matches.Add($"mutual connections in Workspace ({string.Join(", ", mutuals.WorkspaceMutualNames)})");
        else if (mutuals.TotalMutualCount > 0)
            matches.Add($"mutual connections ({mutuals.TotalMutualCount})");
        return matches;
    }

    private static (int TitleOverlap, int DepartmentOverlap) CountRoleOverlap(TargetPerson target, LinkedInCandidate candidate)
    {
        var candidateRoleTokens = TokenizeWords($"{candidate.Headline} {candidate.Snippet}");
        return (CountTokenOverlap(TokenizeWords(target.JobTitle), candidateRoleTokens),
            CountTokenOverlap(TokenizeWords(target.Department), candidateRoleTokens));
    }

    private static int CountTokenOverlap(HashSet<string> targetTokens, HashSet<string> candidateTokens)
    {
        if (targetTokens.Count == 0 || candidateTokens.Count == 0) return 0;
        var count = 0;
        foreach (var token in targetTokens)
        {
            if (candidateTokens.Contains(token) ||
                (RoleSynonyms.TryGetValue(token, out var synonyms) && synonyms.Any(candidateTokens.Contains)))
                count++;
        }
        return count;
    }

    private static ((string CanonicalUrl, LinkedInCandidate Candidate) Winner, string Note)? TrySelectBestCandidate(
        TargetPerson target,
        List<(string CanonicalUrl, LinkedInCandidate Candidate)> plausible,
        IReadOnlySet<string>? workspaceColleagueNames)
    {
        var geoNarrowed = TryNarrowByGeography(target, plausible);
        if (geoNarrowed is not null) return geoNarrowed;

        var scored = plausible.Select(item =>
        {
            var geo = AssessGeography(target, item.Candidate);
            var (titleOverlap, deptOverlap) = CountRoleOverlap(target, item.Candidate);
            var mutuals = AssessMutuals(item.Candidate, workspaceColleagueNames);
            return (Item: item, Geo: geo, RoleScore: titleOverlap + deptOverlap, Mutuals: mutuals);
        }).ToArray();

        // Break a tie when exactly one non-country-conflicting candidate has Workspace colleague mutuals
        // while every other candidate has zero mutual connections.
        var withWorkspaceMutuals = scored.Where(entry =>
            entry.Mutuals.WorkspaceMutualNames.Length > 0 && entry.Geo.Kind != GeoMatchKind.CountryConflict).ToArray();
        if (withWorkspaceMutuals.Length == 1 &&
            scored.Where(entry => entry.Item.CanonicalUrl != withWorkspaceMutuals[0].Item.CanonicalUrl)
                  .All(entry => entry.Mutuals.TotalMutualCount == 0))
        {
            var winner = withWorkspaceMutuals[0];
            return (winner.Item,
                $"mutual connections in Workspace ({string.Join(", ", winner.Mutuals.WorkspaceMutualNames)}; best match among {plausible.Count} candidates)");
        }

        // Break a same-state tie only when every candidate has concrete matching state evidence
        // and exactly one candidate matches role/department (unknown/broad-location rivals remain ambiguous).
        if (scored.All(entry => entry.Geo.Kind == GeoMatchKind.ExactState))
        {
            var withRole = scored.Where(entry => entry.RoleScore > 0).ToArray();
            if (withRole.Length == 1)
                return (withRole[0].Item, $"role/title (best match among {plausible.Count} candidates)");
        }

        return null;
    }

    private static string[] SelectVerificationUrls(
        List<(string CanonicalUrl, LinkedInCandidate Candidate)> plausible,
        IReadOnlySet<string>? workspaceColleagueNames)
    {
        var unverifiedWithMutuals = plausible
            .Where(item => string.IsNullOrWhiteSpace(item.Candidate.CurrentJobLocation) &&
                           string.IsNullOrWhiteSpace(item.Candidate.CurrentJobState) &&
                           string.IsNullOrWhiteSpace(item.Candidate.CurrentJobCountry))
            .Select(item => (item.CanonicalUrl, Mutuals: AssessMutuals(item.Candidate, workspaceColleagueNames)))
            .Where(entry => entry.Mutuals.WorkspaceMutualNames.Length > 0 || entry.Mutuals.TotalMutualCount > 0)
            .OrderByDescending(entry => entry.Mutuals.WorkspaceMutualNames.Length)
            .ThenByDescending(entry => entry.Mutuals.TotalMutualCount)
            .Take(2)
            .Select(entry => entry.CanonicalUrl)
            .ToArray();
        return unverifiedWithMutuals;
    }

    private static ((string CanonicalUrl, LinkedInCandidate Candidate) Winner, string Note)? TryNarrowByGeography(
        TargetPerson target,
        List<(string CanonicalUrl, LinkedInCandidate Candidate)> plausible)
    {
        var targetState = CanonicalizeState(target.OfficeState);
        var targetCountry = ResolveTargetCountry(target.OfficeCountry, targetState);

        if (targetState is not null)
        {
            var matched = new List<((string CanonicalUrl, LinkedInCandidate Candidate) Item, bool UsedCurrentJob)>();
            var unknown = 0;
            foreach (var item in plausible)
            {
                var (candState, usedCurrentJobState) = ResolveEffectiveState(item.Candidate);
                var (candCountry, _) = ResolveEffectiveCountry(item.Candidate, candState);
                if (string.Equals(candState, targetState, StringComparison.Ordinal))
                    matched.Add((item, usedCurrentJobState));
                else if (candState is null && (targetCountry is null || candCountry is null ||
                    string.Equals(candCountry, targetCountry, StringComparison.Ordinal)))
                    unknown++;
            }
            if (matched.Count == 1 && unknown == 0)
            {
                var label = matched[0].UsedCurrentJob ? "current-job location" : "location";
                return (matched[0].Item, $"{label} (narrowed {plausible.Count} candidates by state)");
            }
        }

        if (targetCountry is not null)
        {
            var matched = new List<((string CanonicalUrl, LinkedInCandidate Candidate) Item, bool UsedCurrentJob)>();
            var unknown = 0;
            foreach (var item in plausible)
            {
                var (candState, _) = ResolveEffectiveState(item.Candidate);
                var (candCountry, usedCurrentJobCountry) = ResolveEffectiveCountry(item.Candidate, candState);
                if (string.Equals(candCountry, targetCountry, StringComparison.Ordinal))
                    matched.Add((item, usedCurrentJobCountry));
                else if (candCountry is null)
                    unknown++;
            }
            if (matched.Count == 1 && unknown == 0)
            {
                var label = matched[0].UsedCurrentJob ? "current-job location" : "location";
                return (matched[0].Item, $"{label} (narrowed {plausible.Count} candidates by country)");
            }
        }

        return null;
    }

    private static GeoAssessment AssessGeography(TargetPerson target, LinkedInCandidate candidate)
    {
        var (candState, usedCurrentJobState) = ResolveEffectiveState(candidate);
        var targetState = CanonicalizeState(target.OfficeState);
        var (candCountry, usedCurrentJobCountry) = ResolveEffectiveCountry(candidate, candState);
        var targetCountry = ResolveTargetCountry(target.OfficeCountry, targetState);
        var usedCurrentJob = usedCurrentJobState || usedCurrentJobCountry;

        if (targetCountry is not null && candCountry is not null &&
            !string.Equals(candCountry, targetCountry, StringComparison.Ordinal))
            return new(GeoMatchKind.CountryConflict, candState, targetState, candCountry, targetCountry, usedCurrentJob);

        if (targetState is not null)
        {
            if (candState is not null)
            {
                return string.Equals(candState, targetState, StringComparison.Ordinal)
                    ? new(GeoMatchKind.ExactState, candState, targetState, candCountry, targetCountry, usedCurrentJob)
                    : new(GeoMatchKind.CountryWithDifferentState, candState, targetState, candCountry, targetCountry, usedCurrentJob);
            }
            if (targetCountry is not null && candCountry is not null &&
                string.Equals(candCountry, targetCountry, StringComparison.Ordinal))
                return new(GeoMatchKind.CountryWithUnknownState, candState, targetState, candCountry, targetCountry, usedCurrentJob);
            return new(GeoMatchKind.Unknown, candState, targetState, candCountry, targetCountry, usedCurrentJob);
        }

        if (targetCountry is not null && candCountry is not null &&
            string.Equals(candCountry, targetCountry, StringComparison.Ordinal))
            return new(GeoMatchKind.CountryOnly, candState, targetState, candCountry, targetCountry, usedCurrentJob);

        return new(GeoMatchKind.Unknown, candState, targetState, candCountry, targetCountry, usedCurrentJob);
    }

    private static (string? State, bool UsedCurrentJob) ResolveEffectiveState(LinkedInCandidate candidate)
    {
        var jobState = ResolveStateFromFields(candidate.CurrentJobState, candidate.CurrentJobCountry, candidate.CurrentJobLocation);
        if (jobState is not null) return (jobState, true);
        return (ResolveStateFromFields(candidate.LocationState, candidate.LocationCountry, candidate.Location), false);
    }

    private static (string? Country, bool UsedCurrentJob) ResolveEffectiveCountry(LinkedInCandidate candidate, string? resolvedState)
    {
        var jobCountry = ResolveCountryFromFields(candidate.CurrentJobCountry, candidate.CurrentJobLocation,
            ResolveStateFromFields(candidate.CurrentJobState, candidate.CurrentJobCountry, candidate.CurrentJobLocation));
        if (jobCountry is not null) return (jobCountry, true);
        return (ResolveCountryFromFields(candidate.LocationCountry, candidate.Location, resolvedState), false);
    }

    // True when the location that would be used names an ambiguous place (such as Georgia) with no
    // explicit country evidence, so it can neither support nor conflict with the target's geography.
    private static bool HasAmbiguousPlace(LinkedInCandidate candidate)
    {
        var job = ResolveState(candidate.CurrentJobState, candidate.CurrentJobCountry, candidate.CurrentJobLocation);
        if (job.IsAmbiguous) return true;
        if (job.State is not null ||
            ResolveCountryFromFields(candidate.CurrentJobCountry, candidate.CurrentJobLocation, job.State) is not null)
            return false;
        return ResolveState(candidate.LocationState, candidate.LocationCountry, candidate.Location).IsAmbiguous;
    }

    private static string? ResolveStateFromFields(string? explicitState, string? explicitCountry, string? rawLocation) =>
        ResolveState(explicitState, explicitCountry, rawLocation).State;

    private static (string? State, bool IsAmbiguous) ResolveState(string? explicitState, string? explicitCountry, string? rawLocation)
    {
        if (!string.IsNullOrWhiteSpace(explicitState))
        {
            var canonical = CanonicalizeState(explicitState);
            // A spelled-out ambiguous name (Georgia) in a structured state field still needs explicit country
            // evidence; the postal code GA is unambiguous.
            if (canonical is not null && AmbiguousPlaceNames.Contains(canonical) &&
                !UsStateByCode.ContainsKey(NormalizeText(explicitState)))
                return QualifyStateName(canonical, false, ResolveCountryFromFields(explicitCountry, rawLocation, null));
            return (canonical, false);
        }
        if (string.IsNullOrWhiteSpace(rawLocation))
            return (null, false);

        // Strip LinkedIn workplace suffixes such as " · On-site", " · Hybrid", or " - On-site".
        var primaryLocation = rawLocation.Split(['·', '•'], 2)[0].Split(" - ", 2, StringSplitOptions.None)[0];
        var segments = primaryLocation
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0) return (null, false);

        // Avoid mistaking "Washington DC..." or "Washington, New Jersey, United States" for Washington state.
        var lastNormalized = NormalizeText(segments[^1]);
        if (segments.Length >= 2)
        {
            var hasTrailingCountry = LooksLikeCountry(lastNormalized);
            var stateIndex = hasTrailingCountry ? segments.Length - 2 : segments.Length - 1;
            var candidateSegment = NormalizeText(segments[stateIndex]);
            if (UsStateByCode.TryGetValue(candidateSegment, out var fromCode)) return (fromCode, false);
            if (UsStateNames.Contains(candidateSegment))
                return QualifyStateName(candidateSegment, hasTrailingCountry, explicitCountry);
            if (segments.Length >= 3 && hasTrailingCountry && candidateSegment.Length > 0)
                return (candidateSegment, false);
        }
        else
        {
            if (lastNormalized.Contains("washington dc", StringComparison.Ordinal) ||
                lastNormalized.Contains("washington d c", StringComparison.Ordinal))
                return (null, false);
            if (UsStateNames.Contains(lastNormalized))
                return QualifyStateName(lastNormalized, false, explicitCountry);
        }

        return (null, false);
    }

    // A US state name that is also a country (Georgia) is only a state when the location carries a
    // trailing country or an explicit United States country; otherwise it stays unresolved.
    private static (string? State, bool IsAmbiguous) QualifyStateName(
        string stateName, bool hasTrailingCountry, string? explicitCountry)
    {
        if (hasTrailingCountry || !AmbiguousPlaceNames.Contains(stateName)) return (stateName, false);
        if (string.IsNullOrWhiteSpace(explicitCountry)) return (null, true);
        return string.Equals(CanonicalizeCountry(explicitCountry), "united states", StringComparison.Ordinal)
            ? (stateName, false)
            : (null, false);
    }

    private static string? ResolveCountryFromFields(string? explicitCountry, string? rawLocation, string? resolvedState)
    {
        if (!string.IsNullOrWhiteSpace(explicitCountry))
            return CanonicalizeCountry(explicitCountry);
        if (!string.IsNullOrWhiteSpace(rawLocation))
        {
            var primaryLocation = rawLocation.Split(['·', '•'], 2)[0].Split(" - ", 2, StringSplitOptions.None)[0];
            var segments = primaryLocation
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length > 0)
            {
                var last = NormalizeText(segments[^1]);
                if (CountryAliases.TryGetValue(last, out var aliased)) return aliased;
                if (LooksLikeCountry(last)) return last;
                if (segments.Length >= 3 && !UsStateByCode.ContainsKey(last) && !UsStateNames.Contains(last))
                    return last;
            }
        }
        if (resolvedState is not null && UsStateNames.Contains(resolvedState))
            return "united states";
        return null;
    }

    private static string? CanonicalizeState(string? rawState)
    {
        var normalized = NormalizeText(rawState);
        if (normalized.Length == 0) return null;
        if (UsStateByCode.TryGetValue(normalized, out var fullName)) return fullName;
        if (normalized is "washington dc" or "washington d c") return "district of columbia";
        return normalized;
    }

    private static string? ResolveTargetCountry(string? rawCountry, string? resolvedState) =>
        CanonicalizeCountry(rawCountry) ??
        (resolvedState is not null && UsStateNames.Contains(resolvedState) ? "united states" : null);

    private static string? CanonicalizeCountry(string? rawCountry)
    {
        var normalized = NormalizeText(rawCountry);
        if (normalized.Length == 0) return null;
        return CountryAliases.TryGetValue(normalized, out var canonical) ? canonical : normalized;
    }

    private static bool LooksLikeCountry(string normalizedSegment) =>
        CountryAliases.ContainsKey(normalizedSegment) ||
        normalizedSegment is "canada" or "india" or "ireland" or "germany" or "france" or "spain" or
            "italy" or "mexico" or "brazil" or "australia" or "japan" or "china" or "israel" or
            "portugal" or "hungary" or "chile" or "netherlands" or "sweden" or "switzerland" or "singapore" or
            "poland" or "romania" or "czechia" or "czech republic" or "austria" or "belgium" or
            "denmark" or "norway" or "finland" or "new zealand" or "south korea" or "taiwan" or
            "vietnam" or "philippines" or "colombia" or "argentina" or "peru" or "egypt" or
            "nigeria" or "south africa" or "united arab emirates" or "saudi arabia" or "turkey" or
            "greece" or "ukraine";

    private static string[] TokenizeName(string? name) =>
        NormalizeText(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static HashSet<string> TokenizeWords(string? text) =>
        NormalizeText(text)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 2 && !StopWords.Contains(token))
            .ToHashSet(StringComparer.Ordinal);

    internal static string NormalizeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var decomposed = input.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var pendingSpace = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (builder.Length > 0)
            {
                pendingSpace = true;
            }
        }
        return builder.ToString();
    }

    private static Dictionary<string, string[]> BuildNicknameMap(string[][] groups)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var name in group)
            {
                if (!map.TryGetValue(name, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    map[name] = set;
                }
                foreach (var other in group)
                    if (other != name) set.Add(other);
            }
        }
        return map.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }
}
