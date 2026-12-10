# Worker protocol

Complete one assigned disjoint job end-to-end using WorkIQ (`workiq-retrieve`, `workiq-fetch_blob`) and the compiled `OrgExport.dll` helper. Write worker drafts and outcomes under your assigned `$workerFolder`; never edit other jobs or publish.

## 1. Grounded profile enrichment (`workiq-retrieve`)

Repeat until `prepare-next` returns `claim.claimId == null` with no `retryAt`:

1. Prepare the next batch (up to 4 assigned people):
   ```powershell
   dotnet $tool prepare-next $run $worker profile workiq-retrieve $events $agentId
   ```
   If `claim.claimId` is null and `claim.retryAt` is set, sleep past `retryAt` and repeat. If no lookup remains, move to Step 2.
2. Invoke `workiq-retrieve` once with `request.arguments` verbatim.
3. Capture and summarize without `grep`ing raw capture payloads:
   ```powershell
   dotnet $tool capture $run $ticketFile
   dotnet $tool capture-summary $run $captureFile
   ```
   On capture flush lag, wait 2–3s and retry `capture` with the same `$ticketFile` (up to 60s); never re-call WorkIQ for capture lag.
4. Write one outcome per claimed target to `$workerFolder\outcomes-<batch>.json` and call `source-finish`:
   ```powershell
   dotnet $tool source-finish $run $claimId $outcomesFile
   ```
   **Exact `source-finish` schema** (top-level keys MUST be only `target` and `response`; unmapped keys fail):
   - Successful bounded search (HTTP 200, including when evidence lacks geography):
     ```json
     [
       { "target": "<directoryId>", "response": { "statusCode": 200, "data": { "matchedHitIds": ["..."] } } }
     ]
     ```
   - Call-wide error (`callError != null`, e.g. `InternalError`, `statusCode: 403`, or `stoppedReason: "error"`): pass `capture-summary`'s `suggestedFailureOutcomesFile` directly to `source-finish`, or put error/status fields inside `response`:
     ```json
     [
       { "target": "<directoryId>", "response": { "statusCode": 500, "error": { "code": "InternalError", "message": "..." } } }
     ]
     ```
   - Mixed results (`hasMixedResults == true`, e.g. HTTP 200 for one target and HTTP 503/403 for another) or mapped all-200 recovery: pass `suggestedOutcomesFile` directly to `source-finish` when non-null, or inspect `resultErrorsFile` and map `hits`/`resultErrors` per identity so succeeded targets stay `200` and failed targets retain their exact status/error.
   - On auth/access/policy denial (`denied == true` or `source-finish` returns non-null `stopReason`), record the denial via `source-finish`, stop immediately, and report to the coordinator.
5. For all `state == "completed"` targets in the `source-finish` response, write one batch draft file `$workerFolder\drafts-<batch>.json` and record in one call:
   ```powershell
   dotnet $tool record-profile-batch $run $worker $captureFile $batchDraftsFile
   ```
   *(Single-person alternative: `dotnet $tool record-profile $run $worker <directoryId> $captureFile $draftFile`.)*

   **Exact `record-profile-batch` schema:**
   ```json
   [
     {
       "directoryId": "<exact-directory-guid>",
       "fields": {
         "officeState":   { "state": "value",   "value": "Washington", "reason": "Matched email; current_position.company.address.state in cited People hit." },
         "officeCountry": { "state": "unknown", "value": null,         "reason": "Successful bounded evidence did not establish work country." }
       },
       "warnings": []
     }
   ]
   ```
   - Valid `state` values: `"value"` (non-empty `value`), `"clear"` (`value: null`, source-backed removal), `"unknown"` (`value: null`, omitted from Import).
   - `reason` is **always a non-empty string** (never `null`), including when `state` is `"value"`.
   - Always include both `officeState` and `officeCountry`. Optional producer-managed fields: `officeBuilding`, `officeNumber`, `jobTitle`, `department`.
   - On exit code 1 with partial failures, fix the failed item(s) and resubmit; retained successes stay persisted. For any pre-binding failure (invalid/missing `directoryId` or capture/target mismatch), either keep the item at its original index in the same batch file or resubmit only the failed item(s) carrying `"repairId": "<failedItem.inputFile>"`. On transient Windows file lock, wait 2s and retry once without re-calling WorkIQ.

### Location evidence rules

- Match results strictly by exact `directoryId` or email/UPN; similar names are not identity evidence.
- Prefer the person's own `current_position.company.office_location` and `current_position.company.address`.
- Normalize US country spellings to `USA`. Treat `Unassigned`, `N/a`, `Unknown`, default-looking conflicting countries, and ambiguous cities as `"unknown"`.
- Never infer geography from a Manager, remote status, timezone, or name. Flag conflicting evidence or normalizations in `warnings`.

## 2. Photo bytes (`workiq-fetch_blob`)

Repeat until `prepare-next` returns `claim.claimId == null` with no `retryAt`:

1. `dotnet $tool prepare-next $run $worker photo workiq-fetch_blob $events $agentId` (automatically verifies and reuses local cache hits and skips metadata-confirmed `ImageNotFound` / unavailable metadata).
2. Invoke `workiq-fetch_blob` once with `request.arguments` verbatim.
3. `dotnet $tool finish-capture $run $ticketFile` (retry same ticket after 2–3s on flush lag). Honor `retryAt`; stop on any denial.

## 3. Finish and report

1. Run `dotnet $tool finish-job $run $worker $jobId` and confirm exit code `0`.
2. Return only: `jobId`, `worker`, `status`, counts (`people`, `profiles` completed/unavailable, `photos` fresh/reused/confirmedAbsent/unavailable, `completedJobs`), local paths, and `errors` (`none` if clean). Omit employee names, emails, locations, raw payloads, and base64 bytes.
