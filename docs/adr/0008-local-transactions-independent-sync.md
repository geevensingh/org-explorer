# Local transactions with independent snapshot synchronization

**Status:** Implemented as the normal Create/Open path (#91-#100).
Final joint-delivery acceptance requires fresh normal and full rich-scale hosted
verification of the exact integration candidate; implementation is not that evidence.

Use local SQLite outside the synchronized folder as the authoritative workspace
store, and exchange validated, complete logical snapshots through the existing
external folder provider. This replaces readable canonical files and direct
external editing in [ADR 0001](0001-readable-files-external-sync.md), and the
storage/publication architecture and mandatory safe-close veto in
[ADR 0007](0007-incremental-workspace-storage.md). Those ADRs retain historical
rationale only; there is no hidden legacy authority or direct-file writer.

Local durability must not depend on synchronization, and navigation must not
depend on either. Local failures or unresolved divergence pause edits, not
browsing; synchronization outages alone do not pause edits. Normal exit waits
for local commit and—when a synchronization folder is configured or being
configured—latest publication, while an informed Exit anyway always exits.
Preserve both divergent versions for explicit selection instead of merging or
using last-writer-wins.

*December 7, 2026 amendment (approved design; implementation and hosted
verification pending):* Because the everyday toolbar now persistently displays
a muted **"Not configured"** synchronization indicator whenever an open local
SQLite Workspace has no synchronization folder configured (`Folder` is null and
no folder configuration/join is in progress), normal exit for such local-only
Workspaces waits for local commits, retained drafts, local work, and safe update
handoff, then closes cleanly without an unpublished-changes confirmation prompt
(even if an earlier failed Configure/Join attempt left a synchronization error
while `Folder` remained null). Workspaces with a configured synchronization
folder (including pending Join) or an active Configure/Join operation retain the
strict latest-publication normal-exit requirement and informed **Exit anyway**
choice. Internal revision lineage remains tracked so configuring a folder later
still publishes the committed local Workspace.

The trade-off is giving up directly editable canonical files in favor of a
transactional local commit boundary and a separate, eventually consistent
interchange protocol. SQLite does not itself solve synchronization or UI
responsiveness, and its live database must not be folder-synchronized. Complete
snapshots simplify sequential cross-computer use but require validated adoption,
explicit ancestry, resource-safe retention, and separate publication status.
Per-edit operation replication was not selected.

Local SQLite uses WAL with `synchronous=FULL` on every actual connection, verified
before a writer starts. A compatible format-3 store is fully validated before
establishing WAL; unavailable negotiation is explicit, never a rollback-journal
fallback or a logical-format migration. A real independent reader can retain
its coherent older snapshot while a later note generation commits and a fresh
reader observes it. One-writer serialization, the one-second SQLite busy setting,
the queue-inclusive three-second application stall and explicit recovery remain.

The trade-off is local `-wal`/`-shm` state and checkpoint ownership. SQLite's
default automatic checkpoints and last-connection cleanup are retained; neither
normal exit nor Exit anyway adds a blocking checkpoint. A long reader can delay
checkpointing and grow the WAL without making a successful Commit unpublished
or unsaved locally. The main database alone is not a complete backup: never copy
it as an interchange artifact or manually delete a WAL. Complete logical
snapshots include committed, uncheckpointed content and every required resource.
The bundled native SQLite is pinned to the supported `SQLite` NuGet package
3.54.1, retaining the existing Microsoft.Data.Sqlite and SQLitePCLRaw wrappers.
It includes the [WAL-reset fix](https://www.sqlite.org/wal.html#the_wal_reset_bug)
and the [Windows SHM recovery correction](https://sqlite.org/src/info/7c103a0b7d).
If the first exclusive dead-man-switch owner cannot truncate an externally
mapped SHM file, that correction checks an eight-byte header invalidation before
recovering the WAL index. It neither ignores arbitrary I/O errors nor retries
application Open. The package signature and actual loaded native source identity
are verified independently of the package version.

Controlled original-file/owned-process cases reproduce 3.53.4's
`SQLITE_IOERR_TRUNCATE` and require recovery on 3.54.1 while the same external
section stays mapped, including a deliberately stale index with unchanged
committed database/WAL bytes. This proves the mechanism, not the historical
hosted mapping actor or completion of hosted acceptance. It does not claim that
every partial-frame or read-only-SHM race is fixed.

See [the approved design](../reliable-nonblocking-saves.md) for failure behavior,
exit choices, retention, and measurable end-to-end acceptance criteria, and the
[implemented format/protocol](../workspace-format.md) for SQLite format 3 and
self-contained interchange-1 `.oesnapshot` artifacts. No
migration is required; recreating the workspace is acceptable, without deleting
the old one. Snapshots own every required resource byte; no live database or
journal is synchronized. Diagnosing the discarded engine is not an
implementation prerequisite.
