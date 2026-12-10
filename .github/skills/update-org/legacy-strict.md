# Legacy strict runs and manual capture

Use this reference only when resuming a pre-best-effort strict run (`bestEffortEnrichment == null`) or performing manual unprepared capture without `prepare-next`. New runs use `start`, `prepare-next`, and the primary [workflow](workflow.md).

## Manual unprepared capture

Start here only when no `prepare-next` or `prepare-source` claim/ticket exists.

Use the calling session's runtime-provided `events.jsonl` path. A native worker sharing its parent's stream supplies its runtime `agentId` (or legacy `parentToolCallId`); omission selects root-only events.

1. Claim the source call with `source-claim RUN WORKER KIND TARGETS.json` (`structured`: 1–50 paths, host limit 25; `profile`: 1–4 directory IDs; `photo`: 1 `/users/{id}/photo/$value` path).
2. Write a descriptor under your private worker folder with exact configured `toolName`, complete `arguments`, granted `claimId`, and optional worker scope:
   `{"toolName":"<configured WorkIQ tool>","arguments":{...},"claimId":"<granted UUID>"}`.
3. Bookmark before invoking WorkIQ:
   `$ticket = (& dotnet $tool capture-start $run $events $descriptor) | ConvertFrom-Json`
4. Invoke that exact WorkIQ tool once with those arguments, then capture:
   `$capture = (& dotnet $tool capture $run $ticket) | ConvertFrom-Json`
5. Record outcomes with `source-finish RUN CLAIM-ID RESULTS.json` before any further source call. Pass `$capture.requestsFile` and `$capture.responseFile` to `ingest` for structured calls, `$capture.responseFile` to `photo`/`photos` for binary downloads, or reference `$capture.responseFile` in `evidenceFiles` for `profile`/`profiles`.

## Manual observation shape (`profile` / `profiles`)

When writing full manual observation files instead of `record-profile` / `record-profile-batch`:

```json
{
  "directoryId": "authoritative-directory-guid",
  "email": "person@example.test",
  "observedAt": "UTC timestamp of this lookup",
  "fields": {
    "officeState": { "state": "value", "value": "Washington", "reason": "Matched directory ID; company.address.state in cited work-profile evidence." },
    "officeCountry": { "state": "unknown", "value": null, "reason": "Successful lookup did not establish work country." }
  },
  "evidenceFiles": ["absolute local evidence file"],
  "warnings": [],
  "error": null
}
```

All properties are required; `error` is null only when the lookup completed. `observedAt` is the current run's actual lookup time and `evidenceFiles` must point to fresh files from this run.

## Earlier strict runs

Explicit error fragments `Status code is <HTTP status name>` are source statuses (including transient `ServiceUnavailable` and denial `Forbidden`). Recovery checks retained original results with the current classifier without rewriting prior attempts; newly recognized denials persist the invocation stop.

For a strict run (`bestEffortEnrichment == null`), the coordinator pauses dispatch on any `stopReason` or failed read with `accountedFor:false`, settles all active claims (counting distinct unfinished `reads[].attempts[].claimId` values), and applies the standing policy through these coordinator-only commands:

| Command after `dotnet $tool` | Purpose |
|---|---|
| `init LABEL ROOT-ID ACCOUNT-ID` | Creates a legacy strict staging run (new runs use `start`). |
| `source-authorize-best-effort RUN REASON` | Enables best-effort collection before any failed read occurs. |
| `source-authorize-per-read-recovery RUN REASON` | Records standing per-read recovery approval for transient failures. |
| `source-authorize-matching-error-recovery RUN KIND TARGET REASON` | Records an approved unclassified error match (appends; never replaces earlier approvals). |
| `source-authorize-not-found-recovery RUN KIND TARGET REASON` | Grants a second attempt for an exact failed photo-404 read (requires fresh successful metadata). |
| `source-authorize-unclassified-recovery RUN KIND TARGET REASON` | Grants a second attempt after explicit user approval for an unclassified failure. |
| `source-recover RUN` | Enrolls newly eligible failed reads after all active claims settle. |
| `source-omit-photo RUN DIRECTORY-ID REASON` | Records standing exhausted-photo omission after two failed downloads with fresh metadata (`omitted:true`, distinct from `ImageNotFound`). |

- **Transient failure:** verify `perReadRecovery` is recorded, then run `source-recover`.
- **Known unclassified profile error:** on first occurrence, run `source-authorize-matching-error-recovery` citing the standing policy, then `source-recover`.
- **Photo download 404:** run `source-authorize-not-found-recovery` (directly grants the second attempt without `source-recover`).
- **Exhausted non-denied photo:** run `source-omit-photo` (retains failed receipts and sets `accountedFor:true`; report separately from confirmed `ImageNotFound`).
- **Other unclassified failure:** preserve diagnostics and obtain explicit user approval before `source-authorize-unclassified-recovery`.

Authorization commands return only their authorization object; inspect `source-status` afterward. Honor the latest returned `retryAt` across the whole invocation. Denials cannot be waived or omitted.
