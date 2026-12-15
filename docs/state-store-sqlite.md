# SQLite state store

`CfSharp.Storage.Sqlite` is the official durable implementation of the core state contracts. The
application supplies its absolute path and owns its backup and retention policy.

## Choose a safe location

The database must be outside the managed sync root and must not contain file content, credentials,
or provider-specific business data. A per-account location under a protected application-data
directory is a practical default:

```text
C:\ProgramData\ExampleProvider\Accounts\account-42\cfsharp.db
```

One database is bound to one sync root and one active CfSharp owner. Do not open the same database
from two unrelated provider sessions.

Construct `SqliteCloudStateStoreFactory` while the application identity can read its deployed
assemblies, before entering an impersonated namespace role. Construction initializes Microsoft.Data.Sqlite
and the bundled SQLite provider without opening a connection or database, creating directories or
acquiring file ownership. SQLite can otherwise defer a provider initializer until `sqlite3_db_config`
during `OpenAsync`; an impersonated MSIX process may then be denied access to a packaged framework
assembly that was not previously loaded. Initialization failures retain their original exception
chain. Provider selection follows Microsoft.Data.Sqlite's normal initialization. The factory does not install a resolver,
capture a token or change the identity used by any subsequent file or store operation. Applications
that explicitly select another SQLitePCL provider must initialize its dependencies in a suitable
execution context themselves.
Optional cleanup diagnostics are isolated from normal transaction compilation. An unavailable
diagnostic assembly or a throwing trace listener cannot change a committed result or mask the
exception already being unwound during transaction disposal.

Main, WAL (`-wal`), shared-memory (`-shm`) and `.cfsharp.lock` files must each be regular,
single-hard-link files. A pre-existing multiple-link layout is rejected with `InvalidPath` before
SQLite initialization or migration. The provider does not remove aliases, reset journals or repair
such layouts automatically. Preserve the complete database/sidecar set and resolve its ownership
offline before reopening. Valid existing single-link stores need no schema or data migration.

Ownership also holds a non-waiting exclusive kernel byte-range lock on each retained main/WAL/SHM
file handle. This lock identifies the physical file across names and processes; a hard link added
after validation cannot admit a second provider owner. The protocol byte at offset `2^62` is beyond
SQLite's data and normal lock ranges and does not allocate or alter file content. A competing lock
returns `AlreadyInUse` with the underlying Win32 error. Existing no-delete parent/main/sidecar
handles, reparse checks, root containment and permanent root binding remain in force. Shared or
retargeted sidecars and lock aliases are likewise rejected; genuinely independent databases remain
independent. Each store owns one unpooled SQLite connection and uses it for serialized transactions.
The physical locks stay held until that connection closes, including during failed initialization.
An unsuccessful contender cannot release another owner's locks.

This is a cooperative official-provider ownership protocol. It does not attest arbitrary database
integrity or exclude unrelated SQLite clients, direct file writes or mapped I/O. In particular,
older provider versions lack this physical-lock protocol: upgrade all participating owners and
keep application state protected rather than mixing versions to access an aliased database.

## Transaction semantics

The provider uses transactions, foreign keys, WAL mode, bounded lock waits, and durable checkpoints.
Dispose an uncommitted transaction to roll back. Windows namespace operations and SQLite transactions
cannot be one physical transaction; if the namespace succeeds and the store fails, the managed
exception identifies the coordination boundary so the application can reconcile.

After a transaction fails, the provider checks whether SQLite already rolled it back. If SQLite
still has an active transaction and rollback fails, the store rejects further transactions.
Dispose and reopen it to continue. Closing the connection discards the remaining uncommitted work.

Dispose the store after its last transaction ends. Before closing the connection and releasing
file ownership, disposal asks SQLite to checkpoint and truncate the WAL without waiting for
other clients. If a direct SQLite client prevents checkpointing all frames, the remaining
committed frames stay in the WAL for SQLite to replay. The verified WAL and shared-memory files
remain available for reuse across opens. Include them in offline recovery and use SQLite's
backup mechanisms for a consistent live backup.

## Backup and recovery

Treat the database as coordination state that must be backed up according to the account's policy.
After a crash, reopen the same path and let durable checkpoints, tombstones, and journal state drive
replay. Do not repair the file by deleting the WAL or by replacing the database with an empty file.

## Custom stores

Applications that need another database can implement `ICloudStateStoreFactory`,
`ICloudStateStore`, and `ICloudStateTransaction`. Preserve the same commit, rollback, ownership,
checkpoint, and retry semantics; the high-level API does not require SQLite.

### Exact conflict counts

Every official SQLite transaction exposes `ICloudConflictCount` on `Conflicts`. For a status
snapshot, count once and look up only the notification candidates in the same transaction.
The preview limit applies only to the lookups. Missing IDs do not reduce the total.

```csharp
await using ICloudStateTransaction read = await store.BeginTransactionAsync(cancellationToken);
if (read.Conflicts is not ICloudConflictCount counter)
{
    throw new NotSupportedException("This state store cannot count conflicts without listing them.");
}

long total = await counter.CountAsync(cancellationToken);
List<CloudConflictState> preview = [];
foreach (Guid id in candidateIds.Take(50))
{
    if (await read.Conflicts.GetAsync(id, cancellationToken) is { } conflict)
    {
        preview.Add(conflict);
    }
}
```

The total matches `ListAsync` at the same point, including rows without an item or application
projection. It reflects this transaction's inserts, replacements and removals. SQLite executes
`COUNT(*)` on the owning connection without returning individual IDs or payloads. Managed memory
for the count stays bounded even when SQLite must visit more index pages. The read leaves the
transaction open and does not acknowledge or resolve conflicts.

The capability is optional for custom stores. A transaction wrapper can return
`inner.Conflicts` directly. If it wraps the repository too, expose `ICloudConflictCount` only
when the inner repository supports it and forward the cancellation token on the same transaction.
Keep the count and candidate reads sequential and finish them before disposing the transaction.

### Optional bounded journal paging

SQLite implements `ICloudOperationJournalPaging` on each transaction's `Operations` repository.
Capture `GetHighWaterSequenceAsync()` once, then call `ReadPageAsync(after, through, limit)` with
an exclusive lower bound, the captured inclusive upper bound, and a limit from 1 through 4096.
Use `LastScannedSequence` directly as the next lower bound. The sequence index bounds both the
query and its memory use; one extra row determines `HasMore` without advancing past that row.
Later enqueues stay outside the scan, and concurrent acknowledgements may leave sequence gaps or
an empty next page. A terminal empty page returns the upper bound and never waits.

Pages own no reader or transaction and do not acknowledge operations or update item revisions.
The legacy `ICloudOperationJournal` contract is unchanged: custom stores may opt into paging on
their repository, preserving monotonic enqueue sequences and transactional read semantics.

### Schema 8 recovery fence

Schema 6 preserves the existing table layout and data while fencing directory object provenance,
move preparation, and completion-receipt recovery. It includes schema 5's remote placeholder
creation and observation-reconciliation fence. Versions 0 through 5 upgrade in place, retaining
item IDs, revisions, tombstones, journal sequences and payloads, suppressions, and checkpoints.
Schema 7 additionally fences original remote-file-move preparations and feed observation recovery.
Versions 0 through 6 upgrade in place without fabricating proof for legacy interrupted file moves.
Schema 8 adds sealed original remote-Delete inventories and per-member native/projection receipts,
including pending observation fences. Versions 0 through 7 upgrade atomically without inventing
ownership for legacy interrupted deletions; an absent original without proof remains unresolved.
Older SQLite packages reject version 8 before accessing its recovery metadata. Do not downgrade
the schema number manually. Back up state before upgrading and use matching core and SQLite packages.

Custom stores must enforce the same protocol boundary when opening persistent state with older
runtimes. Preserve CfSharp-owned checkpoint names and values transactionally, including immutable
preparations and receipts; never treat them as disposable caches or infer native ownership from an
item path. The schema fence changes protocol compatibility, not the replaceable core interfaces.

Upgrading a preview.3 schema-5 database retains all six repositories, original journal sequences
and retry fields, remote cursors/fingerprints, echo counts, and tombstones. The new directory
protocol is used only after that durable schema fence commits. Reopening an upgraded database
with an older package is rejected; do not rewrite its version to force a downgrade.
Custom stores keep the existing interfaces and may optionally implement journal paging. They must
atomically retain directory preparation, membership, projection receipt, item rows, and feed
checkpoint/journal updates when the core coordinates a move. Never inspect or overwrite CfSharp's
private namespace checkpoint payloads to fabricate recovery provenance.

### Schema 9: retired paths and distinct generations

Schema 9 upgrades versions 0–8 and fences older core/provider recovery protocols. It removes both
forms of the unconditional path constraint, retaining every original row and path. Item IDs and
opaque remote IDs remain unique across all generations. A partial Unicode case-insensitive index
permits exactly one **live** owner at a path; any number of historical tombstones can retain that
same location. No historical path is cleared, renamed or invented to accommodate a new birth.

`GetByRelativePathAsync` uses an indexed, bounded live-first lookup. If no live owner exists, it
returns the latest tombstone by `UpdatedAt`, with ascending ordinal canonical item ID as a stable
tie breaker. This compatibility fallback is history, not ownership of a present-day native object.
Identity lookups retain each generation, and `ListSubtreeAsync` includes historical rows. Namespace
views select one current generation per path rather than displaying or adopting a predecessor.

SQLite rebuilds only `items` in a transaction to remove its old inline constraint. Foreign-key
actions are disabled on that migration connection before the transaction and checked before
commit; original operation/conflict/suppression references and sequence allocation are retained.
No applied remote fingerprint, cursor, journal payload or item field is repaired by migration.
Back up the store and use matching fixed core/SQLite packages. Older packages reject schema 9;
do not force a downgrade by editing its marker.

Custom stores must enforce the same live-path uniqueness, history retention and deterministic
lookup contracts through the existing public repositories. They must also fence older runtimes
from the new creation receipts and preserve processed-conflict receipts. No private SDK table
editing or provider generation codec is required. See the remote-change guide for already affected
preview.7 states and legacy preparations, which require explicit reconciliation.

### Schemas 10 and 11: remote metadata reconciliation and staged size observations

The official SQLite store commits the schema 11 marker before it opens for application work.
The upgrade preserves the existing tables, item rows, checkpoints, and journal entries. Schema 10
protects durable remote metadata receipts even before the feed starts or a watcher notification
arrives. Schema 11 also protects journaled content observations that await native identity validation.
Preview.16 and other older SQLite providers reject schema 11 with
`SqliteCloudStateStoreError.UnsupportedSchema` before opening the store for application work.

Use matching core and SQLite packages. To roll back, restore the database backup taken before the
upgrade together with its corresponding sync state. Custom stores must enforce the same protocol
boundary before allowing older runtimes to open persistent state containing the new receipts.

### Original tombstone Delete rejection

The explicit `ReconcileRemoteDeleteAsync` protocol uses existing schema-9 checkpoint, conflict
and remote-batch repositories in one official transaction. It needs no SQL migration and does
not rewrite preview.11 tombstones, local journals or existing partial batch fingerprints.
Its versioned receipt is a durable rejection, not native completion evidence. A before-commit
failure/termination retains the original prefix; an after-commit lost return can recover the
same conflict ID through `GetRemoteDeleteReconciliationAsync`. Corrupt or foreign evidence
is refused, never reconstructed from an absent path. Custom transactional stores must provide
the same atomicity and root isolation. Use matching core/SQLite versions for all owners; old
binaries cannot interpret this new conflict reason. See the remote-change guide for the public
integration flow, typed results, budgets and non-destructive dismissal.
