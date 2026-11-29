# Nonaccepting historical reading collector

Temporary branch-only tooling for [#175's approved collection](https://github.com/geevensingh/org-explorer/issues/175#issuecomment-7262864587).
Do not merge this workflow variant or collector into `main` or feature integration.
It is not a product repair, required CI result, timing reference, or explanation
of the earlier timeout. Preparation and local tests never execute UI.

## Entrypoints

From the diagnostic checkout:

```powershell
.\eng\diagnostics\reading-175\Prepare-Reading175.ps1 -ScratchRoot <new-absolute-owned-external-directory>
.\eng\diagnostics\reading-175\Test-Reading175.ps1 -PreparedRoot <that-directory>
dotnet run --project eng\diagnostics\reading-175 -- self-test
```

Preparation checks the fetched historical ref equals
`ce4c17c1926e6b2218e4be92a035bbbab71091a3`, exports that exact Git object,
and prepares `source\` and `tool-build\` outside the checkout. Existing
directories, checkout destinations and reparse-point ancestors are rejected.
Failed preparation is not resumed as a trusted artifact.

Only after coordinator inspection and the single approved hosted dispatch:

```powershell
.\eng\diagnostics\reading-175\Invoke-Reading175.ps1 -ScratchRoot "$env:RUNNER_TEMP\reading175"
```

The existing registered `ci.yml` is deliberately a **diagnostic-only branch
variant**: manual dispatch, one Windows-hosted job, original 15-minute timeout,
no normal push/PR triggers or accepting CI aggregate. The first step starts the
original budget before checkout/SDK/preparation. Do not increase its timeout to
ensure upload. Cancellation or missing upload is missing evidence, not success.
The launcher refuses shared/local execution and changed dispatch/source/tool
bindings; an exclusive marker refuses a second invocation on those outputs.
It does not push, dispatch, create a PR, close a ticket, or merge anything.

## Original-source and outcome preservation

All `src\` bytes, fixtures, manifests, selections and size matrices are exported
from the immutable object. Only the external harness receives method and
existing request/property/whole-predicate wrappers plus two diagnostic files.
Removing wrappers recovers the exact original C# token stream; preprocessing
directives are also checked. Original source-byte hashes and changed overlay
hashes remain distinct. The harness project alone enables unsafe primitive
mapping access. This is source preservation, not bitwise assembly equivalence.

The external runner changes only its candidate-identity binding: `revision`
continues to identify the **real diagnostic workflow SHA**, not a forged
historical GitHub identity. `GITHUB_SHA`, run and attempt are never overridden.
The separately bound observed source remains `ce4c17c`.
The entire original `Invoke-BudgetedDotnet` function is preserved, including
remaining-budget calculation, wait, original process-tree kill and result
publication. Nothing is inserted before/inside that watchdog's kill.
`--high-resolution-reading` still executes the original full
`responsive-workspace` selection, with all original observations and actions.

`execution.json`, `timing.json`, `scenarios.json`, logs, pixels and display
configuration remain the original functional outputs. `binding.json` reports
the original runner outcome separately from collection completeness.
Before entering the runner, `binding.initial.json` is published exclusively
from durably flushed and closed staging bytes. It is explicitly incomplete, with an unknown
functional outcome. Failure to persist it prevents runner entry. Final
enrichment publishes a separate `binding.json`, never overwriting the initial
artifact; both committed artifacts are uploaded. A missing, partial or unreadable final binding
cannot promote initial evidence to a complete collection.
Expected mapping-open/output failures emit a fixed primitive fault marker and
leave original actions/results/exceptions unchanged; no retry is added.
Missing transport, output failure, overflow or race cannot make the collection
complete. A completed collection can still accompany a failed functional run.

## Primitive transport protocol, schema 1

`primitive.bin` is a file-backed mapping opened by the harness when the original
responsive journey enters. There is no per-poll file/console transport and no
UIA observer, sampling thread, stack/heap collection or additional UI action.
The recorder retains no control/provider references, content strings, private
writing, exception messages or unrelated-process names.

The fixed layout is a 256-byte header, 64 thread-state slots of 64 bytes, and
65,536 event slots of 64 bytes: **4,198,656 bytes** for the hosted producer.
Events do not wrap or overwrite. Additional events increment a recorded overflow counter;
outstanding slots continue updating. Extra threads increment `ThreadOverflow`.
Decoded `RecordedOverflow` preserves that counter. `Overflow` is the greater
of that value and `max(0, Attempted - capacity)`, so death between the event
reservation and overflow-counter publication cannot hide exhausted capacity.
Source-site maps are capped at 20,000, source manifests at 5,000 files.
The CLI reader accepts at most 131,072 event slots, never arbitrary-size input.

Each record carries publication version, sequence, producer monotonic ticks,
span/parent, fixed numeric source site, managed thread ID, kind, HResult and a
primitive value. Kinds are `1=entry`, `2=return`, `3=fault`,
`4=first-false`, `6=observed-product-PID`. On return, values mean
`-1=unavailable method result`, `0=null`, `1=present`, `2=true`,
`3=false`, `4=void`; kind 6 instead carries the PID already read by the original
`Window(process)` boundary. Names and string results are never retained.
Primitive record fields use little-endian native Windows layout.

`primitive.json` is decoded **after the original runner returns/terminates**.
Its `Active` entries are the latest published outstanding span per observed
thread, not an independently captured at-kill stack. Resolve span parents and
original entry timestamps through `Events`; an active slot's timestamp may be
the resumption of its parent. A process killed during publication leaves an odd
version or missing event; these are explicit `TornRecords`. Out-of-order or
cross-thread disposal increments `Races`. Producer changes during a read are
flagged. `OutstandingPublicationRaces` flags a returned span still present in
an active slot; it must not be attributed to a stuck provider. Snapshots are
not globally atomic and are never retried.
`UnreturnedEntries` reconstructs each thread's unmatched entry stack from the
bounded committed event prefix. `StackReconciliationRaces` flags missing or
stale active tops, inconsistent nesting/returns or span reservations lacking
committed entries. Even an intact entry with a never-published active slot
makes the snapshot incomplete. Reconstructed entries do not prove a native
request started or a provider blocked; overflow may truncate their history.

The original `Await` lambda's complete predicate is recorded at its first
false return, with its original source site. Short-circuit order, values and
20-second clock are unchanged; no predicate is evaluated again for diagnostics.
This does **not** infer which individual subguard failed. Request sites cover
explicit managed discovery/pattern/input/close calls and actual
`Current/Cached.Property` getters. Unobserved ref/out, async/iterator,
nullable-flow and compiled-only boundaries are listed. Standalone information
struct/property-pattern reads, native APIs, RPCs, storage internals and product
threads are not comprehensively instrumented; method spans retain broader work.

## Binding and perturbation limits

`preparation.json` binds diagnostic checkout, immutable archive, overlay and
tool hashes. `reading175-overlay.json` binds original files, changed files,
numeric sites, excluded boundaries and original watchdog identity.
`binding.initial.json` independently persists the expected transport nonce,
actual diagnostic workflow/run/attempt, observed-source/archive/overlay/tool
identities, original pre-setup clock and
900-second policy, actual SDK/runtime/OS/architecture/image configuration,
before the unchanged runner. `binding.json` additionally binds its initial
artifact's SHA-256, original return/kill completion interval, observed product PID availability,
and actual produced app/workflow/core/persistence/harness disk hashes.
Existing display/pixel artifacts supply their own native DPI/configuration.
Built disk hashes are not loaded-module enumeration or historical binary proof.

The producer binds UTC within a monotonic before/after bracket and records
frequency, PID, actual producer CLR version/architecture (revision `-1` means
unspecified), probe call count, summed recording ticks and maximum recording
ticks. These measure record publication/scope creation, **not total causal
perturbation**: delegate allocation, JIT/GC, mapping, scheduling, compilation
and added setup work can also affect execution. All actual work remains charged
to the original budget; nothing is subtracted. Post-outcome decoding time is
separate. No uninstrumented timing comparator or environment equivalence is
claimed. A later pass does not explain or waive the historical failed run.
An independent per-invocation nonce binds the primitive transport to
`binding.initial.json`; stale outputs and mismatched nonces are rejected. Initial
and final JSON writes are create-new, flushed and bounded to 65,536 bytes.
Each write uses a unique same-directory `.uncommitted-<nonce>` staging path.
Only after `Flush(true)` and close succeed does a no-overwrite rename publish
the exact target name. Failure or termination before that rename leaves no
new authoritative binding, even when staging contains readable
`collectionComplete=true` bytes. Staging files are never collection authority
and are not selected for artifact upload. The non-UI tests inject only the
external durable-flush boundary; native invocation always uses the real flush.
Both binary
and decoded output hashes are retained.

The non-UI contracts exercise persisted boundaries, first-false suppression,
original returns/exceptions, fixed-capacity overflow, torn publication,
scope races, unavailable transport/output, source-preserving transformation,
interrupted entry/active publication, unpublished overflow counters, immutable
initial provenance and failed/missing final enrichment,
failed durability and actual owned-process termination after complete bytes
become readable but before final publication,
shared-desktop refusal and an actual owned-process kill using the untouched
original watchdog. They do not reproduce the native reading timeout.
