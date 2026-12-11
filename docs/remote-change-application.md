# Remote change application

Remote transport, authentication, cursors, content bytes, and business conflict policy belong to
the host application. CfSharp applies an immutable batch to the local namespace and records durable
progress around it.

## Submit an immutable batch

```csharp
CloudRemoteChangeBatch batch = new(
    "provider-batch-42",
    initialCursor,
    changes,
    finalCursor);

CloudRemoteApplyResult result = await fileSystem.ApplyRemoteChangesAsync(
    batch,
    new CloudRemoteApplyOptions { ConflictResolver = conflictResolver },
    cancellationToken);
```

Each entry has a durable result. The cursor advances only after the corresponding work is committed.
If a process stops after a partial batch, submitting the same immutable batch resumes at the safe
checkpoint. A retry is expected behavior, not evidence that the provider should create duplicate
namespace entries.

## Conflicts and directories

Conflicts are durable records that the application can resolve explicitly. Directory metadata can
be queried without creating local placeholders; materialized synchronized-directory views are
separate and side-effect free. Neither view performs hidden remote network access.

## Content bytes

Remote file upserts carry metadata and length. A configured content provider hydrates bytes later in
response to Windows demand. Keep authentication tokens, transport cursors, and remote business
payloads in application-owned storage rather than the CfSharp state database.

### Authorizing remote deletion

With the default `PreserveUnsynchronizedLocalContent = true`, a remote Delete retains the local
object and records a durable Delete conflict, including for clean files, empty directories and
fully synchronized trees. This changes the earlier automatic deletion behavior. A user-mode
library cannot exclude arbitrary external attribute writers between its final observation and
native deletion, so a clean snapshot alone is insufficient destructive authorization.

Applications can explicitly select `KeepRemote` through the conflict resolver or
`ResolveRemoteConflictAsync`, or submit the batch with `PreserveUnsynchronizedLocalContent = false`.
These choices authorize destructive deletion, including existing unsynchronized content and
ordinary descendants. They retain sealed inventory, object identity, attribute snapshots, local
operation bindings, native receipts and terminal validation; they do not promise isolation from
concurrent external metadata writes. Native APIs remain available for advanced callers.

A retained conflict is a processed batch entry under the existing cursor contract: its durable
record allows the safe prefix to advance, but the entry reports `Conflict`, not a successful
Delete. Replaying that processed batch does not delete the retained object or duplicate the
conflict. Resolve the conflict explicitly when the application authorizes deletion.

Authorized deletion uses a sealed children-first inventory with a further check before each
mutation. Newly created children are never swept into a fresh recursive enumeration. Concurrent
namespace changes can stop partial deletion, whose original receipts and tombstones remain
available for recovery. Native mutation and durable state are separate resources.
`r`n### Cached content during file upserts

File upserts atomically invalidate hydrated ranges when replacing the placeholder identity and metadata. Subsequent reads obtain the new revision from the content provider. Metadata-only changes retain cached content. The default preservation policy also verifies in-sync state in the native update. If Windows rejects invalidation (for example, a pinned or always-full file), the entry fails with its native error and the durable revision does not advance; CfSharp does not silently change pin or root policies.

For remote `MetadataUpdate`, the default feed policy retains uncertain attribute echoes and requests reconciliation. Applications that can coordinate all relevant writers can declare ownership of those notifications. See [metadata echo coordination](metadata-echo-coordination.md) for the policy, acknowledgement rules, and upgrade behavior.

An in-place metadata update links its preparation to the immutable batch and entry. After
Windows applies the change, the store records native completion before projecting the item
revision. Before first publishing `Applied`, CfSharp checks that the projected row and the
original native object still agree. It holds the object and ancestor namespace guards through
the outcome commit. If the object moved or was replaced, publication fails with the previous
cursor and recovery evidence still durable. If projection rolls back, replay can repair the
original item row and publish the outcome after checking the retained native binding, identity
and original official row. If only the outcome rolls back, replay verifies the already projected
row. Both paths leave the native object untouched and retain the original echo-reconciliation
policy.
If the evidence cannot be verified, the entry remains retryable at the same safe cursor.
A failure that definitively precedes the native call can be attempted again after reconciliation.
If native completion is unproven or the retained outcome can no longer be verified, finish
and acknowledge a full rescan. Then call `ReconcileRemoteMetadataAsync(originalBatch, nextEntryIndex)`
to explicitly close that entry as a durable conflict. Use the returned safe cursor and resume
the original batch. If a sharing or locking failure prevents validation, retry after it clears.
The method preserves the native object, the official item revision and local journal. The
conflict can be dismissed after application reconciliation. KeepRemote leaves it unresolved.
If the call loses its return after committing, repeat with the same batch and ordinal to
read the accepted prefix without creating another conflict.

Explicit `KeepRemote` for a persisted `MetadataUpdate` conflict records native completion
under that conflict ID. If finalization fails, retry `ResolveRemoteConflictAsync` with the same ID
and decision. Verified recovery applies any missing official projection and closes the conflict
without changing the native object's metadata again. If recovery cannot verify the outcome,
reconcile the actual state and dismiss the conflict with `DismissRemoteConflictAsync`.
Dismissal keeps the local journal and any outstanding full rescan requirement.
`r`n### Keeping local content and closing a conflict

`KeepLocal` and `Defer` continue to leave the conflict unresolved. To explicitly close an individual persistent conflict without changing local content, call `DismissRemoteConflictAsync(conflictId)`. `Dismissed` means the unresolved record and a durable receipt were atomically updated. A retry, including after restart, returns `AlreadyDismissed`. `NotFound` means no active record or dismissal receipt exists; it is not proof of successful resolution by another action.

Dismissal neither uploads content nor advances a batch cursor, acknowledges pending uploads, or modifies placeholders. New remote changes may conflict again. Receipts are private coordination checkpoints retained without expiry; applications must not delete or parse them. This additive API requires a transactional custom store and works with the official SQLite store. Storage errors are visible and can be retried. Older binaries cannot interpret dismissal receipts, so use a consistent library version for conflict-center actions.
`r`n### Recovering newly created remote placeholders

New file and directory upserts prepare a durable creation intent before touching the namespace. The native identity is retained for retries; item state and identity-scoped echo suppression commit together, with foreign keys enabled. Batch progress removes the completed intent in its own atomic outcome transaction. If native creation succeeds but persistence fails, replay the unchanged batch to reconcile the same placeholder rather than generating a new item identity.

The local feed retains observations made during an uncommitted creation separately and reports `RequiresFullRescan` before delivering upload candidates. Replay the remote operation first, then reconcile the root and acknowledge the rescan. A rescan acknowledgement cannot discard a still-pending creation. Ordinary subsequent local edits are not suppressed when native state is out of sync. Native creation and the database are not one atomic resource; failures retain recovery evidence and never advance the batch cursor prematurely.

The official SQLite store upgrades to schema 5 to prevent older versions from ignoring this recovery protocol. Do not downgrade an upgraded database. Custom transactional stores remain supported using existing repositories, but all accessing runtimes must use the new protocol version together. Creation transactions contain a synchronous placeholder creation, not hydration or application callbacks.

## Recovering remote file moves (CF-007)

File moves, including case-only renames and exact-path moves, retain a versioned
preparation before namespace mutation. Replay the **same batch**, including its ID, entry order,
fingerprint, IDs, paths, opaque revisions, and cursor envelope. Keep the original
`PreserveUnsynchronizedLocalContent`, `SuppressLocalEcho`, echo lifetime, and observation count.
`MaximumEntries` may change; a resolver instance is not part of the persisted policy.

The preparation belongs to the original store and root. It captures the original official item
state, native placeholder identity separately from official revision, complete volume/root/file
binding, creation/write times and length, and source/destination ancestor bindings and identities.
The native rename uses the inspected object handle with replacement disabled. It requests no data
access and performs no content reads, identity rewrite, hydration, or in-sync transition. Revisions
are opaque: recovery also works when previous and incoming revisions are equal.
Preparation and recovery hold source/destination ancestors with directory-list/read-attribute
access and delete sharing disabled. These handles prevent replacement during native and durable
work without enumerating children. Insufficient access or file-ID/USN support is an explicit error.

Replay authenticates the preparation **before** applying ordinary stale-revision checks:

| Durable/native boundary | Replay behavior |
| --- | --- |
| Preparation committed, original object still at source | Revalidate original conditions and issue the original rename. |
| Local observation requires reconciliation and the original object is still at the source | Keep the object and its local journal, even if the local write changed its length, write time, or in-sync state. Retire the preparation when the `Metadata` conflict and batch progress commit. |
| Original object at exact target, item projection not committed | Verify original binding, identity, metadata, ancestry, and local journal; commit path/revision together without another rename. |
| Item projection committed, original batch outcome missing | Revalidate the same object and projected state; commit the missing original outcome without another rename. |
| Outcome committed, reply lost | Read the original committed prefix and return `AlreadyApplied`. |
| Object, ancestry, state, or local work changed | Return `Failed` with `Error`, `RequiresRetry=true`, and the unchanged safe prefix. Retain evidence for reconciliation; do not manufacture a stale conflict. |

A content notification at either endpoint of a pending file move retains an unbound journal
entry and reconciliation protection. This includes an equal-length write reported only through
LastWrite. Replay can then settle a protected move as a conflict once it verifies that the
original file is still at the source. This also applies when an ordinary object occupies the
observed target. Replay preserves the target, the source, and the original journal entries.
A `Created` notification at either endpoint of a prepared file or directory move retains
an unbound create entry and path protection, including for an empty file or directory. Replay
can publish a `Metadata` conflict while the original source remains in place. Older file move
checkpoints for an observed target creation can recover the unbound entry with the same operation ID.
The original native binding transfers to a durable `Metadata` conflict when a prepared file
or directory move is blocked by a local observation. When pending journal entries block a file
move before preparation, its durable `Move` conflict includes the source binding and ancestor
evidence if CfSharp can authenticate them. Explicit `KeepRemote` rechecks the retained binding
before moving the source, including after restart. The resolution records its preparation before
the native rename so an interruption can be retried with the same conflict ID. Dismissing an interrupted
resolution atomically protects both paths and requires a fresh full rescan. For older directory
resolutions without a progress record, this also applies when the original directory is verified
at its prepared destination and the projection receipt is missing.
When a move conflict has no original native evidence, resolving it by conflict ID leaves it
unresolved. An inline `KeepRemote` for a stale revision can proceed if CfSharp verifies the
source before the callback and matches the same binding and identity during preparation.

Mismatched policy, store/root, or corrupted preparation is rejected with `InvalidDataException`
before normalizing progress. A changed batch fingerprint is rejected with `ArgumentException`.

Recovered entries return `Applied` only after their outcome commits. `AppliedEntryCount` counts
committed outcomes, **including legitimate conflicts**. A fully processed batch has `Status=Applied`
and `RequiresRetry=false`; callers still inspect `Entries` and `ConflictIds`. An unchanged completed
prefix returns `AlreadyApplied` on replay, using the existing batch semantics; this status certifies
the recorded outcome, not that every historical entry was conflict-free. `SafeCursor` advances only
with that durable prefix. CfSharp never publishes an application's separate Adapter cursor.

The projected preparation also captures the post-rename native USN after closing rename-overlapping
handles, so NTFS's accumulated close record is included. Replay rejects subsequent native changes.
`TrackAll` can clear in-sync because of the rename itself; recovery preserves that state rather than
marking the object clean. Before a projected USN exists, recovery requires the original in-sync
condition under the conservative policy. Thus an early interrupted rename that clears in-sync
remains explicitly unresolved; roots using `PreserveForSyncEngine` can preserve that proof boundary.
If ordinary replay cannot verify or finish the original file move, the host can examine the
namespace and call `ReconcileRemoteFileMoveAsync(originalBatch, entryIndex)` to close the attempt.
This records `RemoteFileMoveReconciliationRequired` and advances that entry's safe cursor in the
same transaction that releases the active preparation. Both paths, native objects and local
journal entries are preserved. Resolve the namespace through a fresh full rescan before acknowledging
it. `KeepRemote` leaves this conflict unresolved, and dismissal removes its retained move proof.
The conservative policy rejects nonzero modified content ranges; an explicit force policy retains
its original dirty content and pending journal without acknowledging or marking them clean.

For file moves, the path, revision and echo suppression commit together. For directory moves,
CfSharp records the source revision at preparation and settles the revision after verifying the
namespace projection. The revision decision and any revision write commit together. Replay and
`KeepRemote` use this evidence to preserve later acknowledged revisions. If a legacy directory
move already has a verified namespace projection, replay preserves the durable revision when
the original revision decision is unavailable.
Before publishing a file or directory move as `Applied`, CfSharp rechecks its projected owner and
original native target binding. Namespace guards hold the target through the result commit. If validation fails, the
original safe cursor and move preparation remain available for recovery. Preparation cleanup and original
outcome/progress commit together. Any pre-commit fault leaves evidence; a late exception after commit
is resolved by rereading durable state on the next call. Entry storage failures retain a failed,
retryable prefix and their original exception in `Error`. Outcome storage failures propagate, so a
caller must replay after reopening rather than assume either rollback or success. Storage errors
do not acquire native HRESULTs. Native rename errors preserve their actual HRESULT.

Cancellation before native mutation leaves an unchanged object and any committed preparation.
After native success, item projection finishes without cancellation under the admitted owner
lifetime; cancellation may leave batch outcome publication for replay. One owner's calls serialize,
and disposal waits for admitted work, including recovery transactions. Use one active SDK owner
per root/store. Reopening that pair is supported; simultaneous owners are not a distributed lock.
No conflict resolver or content-provider callback runs inside the rename/projection transaction.

The feed filters a size observation when it can verify the same clean placeholder. Uncertain local
feed observations at either pending path are durably retained and require a full rescan. Before its
first native rename, a protected move checks the source item and both paths within the rename transaction.
If new protection was recorded after preparation, the resulting `Metadata` conflict is available for
explicit resolution after publication. Replay first, reconcile the root, then acknowledge the rescan.
An unfinished file or directory move requires reconciliation in the feed and prevents rescan
acknowledgement until replay settles the entry. Existing journal rows are never acknowledged by
recovery. A changed journal or dirty object leaves the operation unresolved. An explicit force policy
may retain its original pending
operations while moving, but recovery rejects later operations. This fix conservatively refuses
to settle a move after later edits instead of clearing or overwriting them.

### Compatibility and limits

The official SQLite provider upgrades schemas 0–10 in place to **schema 11**, retaining existing
repositories and enforcing foreign keys. Schema 9 introduced retained generations at the same path.
The version check prevents older providers from opening incompatible recovery state. Use matching
core and provider packages.
Custom stores use the existing public repositories and must atomically isolate transactions across
all repositories, preserve opaque checkpoints and their ordinal prefix listing, and fence older
runtimes themselves. Stores lacking those contracts cannot support this protocol. Only metadata
queries and synchronous rename occur inside the native/projection transaction.

Remote file and directory moves submitted through `ApplyRemoteChangesAsync` can replay an
interrupted batch using their durable preparation. For directory moves, replay uses the
original subtree proof and available parent evidence. Call `ReconcileRemoteDirectoryMoveAsync`
to close a prepared directory move as a conflict when ordinary replay cannot safely finish it.
Recovery relies on retained batch and native evidence. Direct lower-level file moves and
standalone conflict resolutions keep their existing contracts.

Preview.5 file gaps without original preparations remain conservative conflicts. Existing durable
conflicts are preserved for review, not silently reclassified during upgrade. Preserve the original
batch, native object, local work, and application evidence for operator reconciliation. Supported
conflict decisions remain explicit policy, not proof that a historical move succeeded. If proof
cannot be restored, retire that store only after application reconciliation and rebuild state in a
new caller-selected store through supported APIs; do not edit private checkpoints or mark a batch
complete manually. This can require reprocessing earlier work and does not complete product cursors.

Native regression tests cover ordinary/case-only moves with SQLite reopen, equal revisions,
preparation/projection/outcome interruptions, ambiguous commits, repeated recovery faults,
replacement/parent changes, dirty state, and pending edits. In-process exceptions followed by
normal disposal are distinct from power loss or hard process termination. Architecture/ordinary-user
results and remaining acceptance-matrix cases must be reported with their actual executed evidence.

## Recovering original remote deletions (CF-008)

For an already-authorized Delete, submit the unchanged original batch again through
`ApplyRemoteChangesAsync`, including its initial/final cursors, change IDs, entry order, opaque
revisions and paths. Recovery also binds
the preservation and echo policies; only the per-call entry limit may change. No application
preparation token, private SQL, revision rewrite or automatic conflict decision is required.
Revisions remain opaque: an omitted previous revision or equal previous/incoming revisions do
not weaken identity or operation-ownership checks.

Before native work, CfSharp commits a versioned preparation containing the original item/native
identity, root/store scope, guarded parent bindings, local-operation fingerprints and the complete
authorized inventory. The exact original official path is stored separately from the native
path spelling, preserving durable state when Windows reports different path casing.
File and directory evidence includes native USNs so equal-length writes with restored timestamps
and later directory metadata changes cannot silently reuse old authorization. Native deletion
targets the inspected handle; it never reopens a mutable path for deletion. Handles exclude competing file writers/deleters,
parent guards prevent ancestor replacement, and metadata queries do not hydrate content.

Deletion requires exclusive data access. Existing readers, including readers that share deletion,
defer the operation before native mutation; close those handles and replay the unchanged batch.
This prevents a reader from leaving the object delete-pending after the SDK closes its handle.

After Windows accepts deletion on the authenticated native object, an acceptance receipt commits
before reopening the path. Attribute-only query handles can delay disappearance despite exclusive
data access. While such a handle remains open, the original entry and local-scan fence stay pending
with their durable receipt; close the handle and replay the unchanged batch, including after restart.
Only observed disappearance permits the exact item tombstone and its projection receipt to commit
atomically. Finally, the original batch outcome, safe prefix/cursor and receipt consumption commit
in one transaction. A failed or
ambiguous commit retains the original durable state for re-reading; an exception does not prove
rollback. Neither preparation nor a matching current tombstone alone proves native completion.

| Interruption | Unchanged original replay |
|---|---|
| Preparation not committed | Protected policy records a conflict; explicit authorization validates and prepares before mutation |
| Authorized preparation committed; original object still present | Revalidate the original object, parents, attributes, native USN and local work |
| Earlier protected preparation; native acceptance not committed | Retain original evidence and report unresolved without another disposition |
| Original absent; no committed native-completion receipt | Explicit unresolved entry; no success cursor |
| Native acceptance committed; object still delete-pending | Retain proof and retry absence verification without deleting again |
| Native receipt committed; tombstone transaction lost | Repair only the original projection after state and absence validation |
| Tombstone/receipt committed; batch outcome lost | Complete the original entry without deleting again or producing a stale conflict |
| Outcome committed; response lost | Return the durable prefix as `AlreadyApplied` without further deletion |

An unprovable or changed recovery is returned as `Failed` with `RequiresRetry`, retaining the
safe prefix and stopping the suffix. `CloudRemoteDeleteRecoveryException` identifies reconciliation
that cannot safely be inferred automatically and exposes the original batch ID, change ID and entry
ordinal. Other native/storage failures retain their error types and native details. If recording
the failure itself fails, both errors are preserved in an aggregate exception. Real pre-application
stale/local conflicts retain ordinary durable conflict semantics. Batch-level `Applied` can include
conflict entries; it does not certify successful deletion of every entry.

### Recursive authorization and replacements

The inventory is sealed before the first mutation, with at most **4096 members** and **8 MiB** of
encoded evidence per operation, including reserved space for both completion timestamps of every
member. Enumeration stops at the member budget and performs no deletion
if sealing fails. Preparation is one bounded transaction; each member uses separate short native
receipt and projection transactions. Children precede their parent. Retries retain that same
inventory and the completed descendant tombstones; they never sweep newly created children into
the old authorization. A remaining/nonempty directory, dirty file, link, pending operation, identity
change or replaced parent stops incomplete work without representing it as an intact-tree conflict.
Directory last-write times can change as authorized children are removed; the directory's own USN
remains part of the sealed evidence. Completed children never exempt a later actual attribute
change or changed USN. An unfinished directory prepared by an older draft without its own USN
remains unresolved. Bindings, original local operations, completion receipts and the empty-directory
native check are also revalidated.

Preparation also stores every member's exact native file-attribute bits and compares them before
disposition, independently of USN and InSync. NTFS may combine repeated attribute changes into one
USN while a write-attribute handle stays open; a later Hidden/System change is still protected even
when that USN and the placeholder's InSync state remain unchanged. Evidence payload version 3
retains these snapshots. Older draft payloads without them remain fenced and unresolved rather
than inferring an attribute snapshot from the current object.

Final native validation follows transaction acquisition and all asynchronous official-state and
journal reads, immediately before native disposition. This detects metadata changes made while
waiting for the store. Windows exempts attribute-only writers from data-sharing exclusion, however;
the native queries and disposition are separate calls, without atomic compare-USN-and-delete
semantics. Default preservation therefore records a conflict before any disposition instead of
claiming that isolation. Explicit destructive authorization accepts this concurrency boundary.

An unfinished preparation from an earlier producer can retain an effective protected policy.
Replay never issues a new native disposition for such a preparation, even when the current native
snapshot matches. It returns `CloudRemoteDeleteRecoveryException` with the original preparation
and any completed descendants retained. Members with durable native-acceptance receipts may still
finish absence verification and projection, and a fully accepted preparation may finish its
original outcome without deleting again. Changing apply options, deleting checkpoints or toggling
private policy flags is not a supported reauthorization path; unresolved earlier preparations
require explicit reconciliation. Force-authorized preparations retain their original recovery.
An inline KeepRemote decision is sealed as effective destructive authorization independently
of the original requested preservation option. Replay of that preparation can complete without
invoking another conflict resolver, while retaining the original batch and apply-policy binding.

A new ordinary file or placeholder at a completed path is never deleted by replay. Its pending
scope remains unresolved until that replacement generation is reconciled, preventing delayed local
observations from reusing the tombstoned identity. A later official generation that prevents exact
projection validation also leaves the original entry unresolved.
Explicit `KeepRemote` resolution performs the same terminal validation inside the transaction
that removes its conflict and recovery evidence, retaining both when a replacement appears.
The explicit force policy can authorize existing ordinary descendants and existing pending local
work, including ordinary descendants already tracked by the local feed. Such descendants are bound
to their native object, exact official state and pending operations without a placeholder identity;
their original journal rows remain intact. Placeholders and the operation root still require
native/official identity agreement. Force still fixes the original inventory and rejects
replacement objects, later work and newly added children. Lower-level native capabilities remain
available; recovery never silently changes preservation policy.

A Delete identifies an existing item by its matched remote/item identity even after a locally
tracked rename. Default preservation still retains its pending move as a Delete conflict;
explicit `KeepRemote` binds and deletes that identity's current official/native path, retaining
the original local journal. Its preparation and terminal parent checks use the bound path; a new
occupant of the old remote spelling is never enlisted in this authorization.

Pending Delete scopes fence local-feed observations and scans until original remote recovery
finishes. Observations remain durable and require a full rescan; rescan acknowledgement cannot
discard a pending Delete. Replay, reconcile the actual namespace including replacement generations,
then acknowledge reconciliation. Echo suppression is separate: expiring echoes cannot remove
unfinished preparation, inventory or receipts. Terminal batch state retains idempotency after
completed evidence is consumed.
Later create/update observations at a tombstoned path also require reconciliation after terminal
completion, rather than resurrecting the historical item ID for the replacement generation.

### Store, lifetime and legacy limits

Use matching core and SQLite packages. Schema **8** atomically fences older runtimes without
rewriting existing items, operations, conflicts or batches. Custom stores must provide the same
atomic isolation across all public transactional repositories and preserve opaque checkpoints and
prefix listing. No stronger distributed lock is implied: one active owner must control a store/root.
Calls serialize under the remote-apply gate and root operation lease; disposal drains admitted work.
Cancellation before mutation can stop safely. After native effects, required receipt/projection
bookkeeping uses the admitted lifetime; cancellation may still interrupt outcome publication, whose
original evidence remains available after complete shutdown and reopening.

Preview.6 gaps have no authenticated Delete preparation. Their absent objects or existing
tombstones are reported as unresolved without advancing a new success cursor. Existing conflicts
are retained and not silently dismissed during migration. Preserve the unchanged batch and
application evidence for operator reconciliation. If original proof cannot be recovered, reconcile
the remote namespace and local work explicitly, then rebuild a new caller-selected store through
supported APIs when necessary. Never edit private checkpoints/tombstones, manufacture
`AlreadyApplied`, or advance the application's separate Adapter/catalog cursor to bypass this state.

Native deletion and SQLite are not a single atomic resource. In particular, hard termination after
deletion but before a durable native receipt can remain unresolved. Native file/empty-directory
tests distinguish injected transaction failures from actual subprocess termination at preparation,
native receipt, projection and outcome boundaries. A new preview and downstream product settlement
require their own exact package/source, architecture and execution-role acceptance evidence; passing
these library tests alone does not establish installed/default-Host product acceptance.
The x64 and ARM64 CI jobs additionally execute the fourteen file/empty-directory receipt cases
under a newly created ordinary local user, retaining the original TRX and verified SID/role/OS
evidence. The account-creation harness runs only on disposable GitHub Actions runners.




## Reconciling an original Delete after a local deletion

An official tombstone is not proof that an original **remote** Delete performed a native
deletion. A prior local `DeleteAsync`, including one whose exact journal operation was already
acknowledged, can therefore leave ordinary remote replay retryable with
`CloudRemoteDeleteRecoveryException`. This is an SDK provenance failure, not a claimed Win32
failure. The strict default remains unchanged.

An application can explicitly reject that exact original entry as a retained conflict using
`ReconcileRemoteDeleteAsync`. This is the minimum non-destructive recovery path: it records
`LocalDeleteReconciliationRequired`, never successful native deletion. It does not verify
application/backend acceptance or offer a stronger local-deletion witness. Pending and already
acknowledged local Deletes are both eligible for **rejection only**.

```csharp
// Keep the received batch, actual zero-based ordinal and original preserving options.
CloudRemoteDeleteReconciliationResult outcome =
    await fileSystem.GetRemoteDeleteReconciliationAsync(originalBatch, ordinal, cancellationToken);
if (outcome.Status == CloudRemoteDeleteReconciliationStatus.NotFound)
{
    outcome = await fileSystem.ReconcileRemoteDeleteAsync(
        originalBatch, ordinal, originalPreservingOptions, cancellationToken);
}

if (outcome.Status is CloudRemoteDeleteReconciliationStatus.RecordedConflict or
    CloudRemoteDeleteReconciliationStatus.AlreadyRecorded)
{
    // Entry.Status is Conflict; NativeMutationAttempted is false. Persist this SDK outcome
    // in the application's own recovery state before deciding its separate product cursor.
    // The stable ConflictId and detailed original result survive a lost return and restart.
    // Only after the application's independent source-effect/ownership proof, it may call:
    // await fileSystem.DismissRemoteConflictAsync(outcome.ConflictId.Value, cancellationToken);
}
// Handle typed refusals explicitly; never replace the batch or edit SDK repositories.
```

The full unchanged request fingerprint, current ordinal, identity, kind, Windows-equivalent path
and any previous revision must match an official tombstone. Paths compare case-insensitively
with normalized separators; the exact request and durable-row spellings remain independently
retained. Equivalent root-path casing on reopen does not change the durable scope.
A new batch starts only at zero;
an existing preview.11 batch can resume at its original partial prefix, including `3/5`.
The SDK never accepts caller-authored success evidence. Existing original native Delete, Move
or creation preparations take precedence and remain intact for their own recovery protocol.
Only preserving options without an application resolver are accepted. Preview.11 did not store
all policy fields for unprepared entries; resubmit the original options. The new receipt binds
subsequent reconciliation calls to those options and never authorizes destructive work.

The conflict, versioned result receipt and **one** ordinal of progress commit together through
the selected transactional store. No later entry runs in this call. Per-entry cursors and the
terminal fallback cursor follow ordinary processed-conflict semantics. An Applied batch containing
this Conflict does not claim an Applied native Delete. Ordinary replay may subsequently return
AlreadyApplied; `GetRemoteDeleteReconciliationAsync` recovers the original conflict and its
commit-time prefix/cursor, even after later entries commit or the conflict is dismissed.

Recording, lookup, conflict queries and explicit dismissal use state-only lifecycle admission.
They acquire no native namespace handles, enumerate no backend, invoke no provider/resolver,
hydrate no content, and acknowledge no local operation. They preserve tombstones, journal IDs,
sequences, payloads, attempts and later objects, including foreign occupants at the retired path.
KeepRemote and KeepBoth cannot execute this rejection; every resolution decision retains Conflict.
Explicit dismissal closes it without asserting physical retirement or accepted source effects.
The owner must be started with the same valid root/store context, but these metadata operations
need no prior application namespace role token or namespace re-audit. A disconnected owner without
a content provider can perform them while application work is disabled, even if registration is
subsequently removed after startup.
They do not bypass normal owner startup/root/store validation or enable ordinary namespace work.

| Result or exception | Meaning |
| --- | --- |
| RecordedConflict / AlreadyRecorded | Newly committed or stable previous rejection; inspect Entry, ConflictId and commit-time progress |
| NotFound | Lookup found no receipt; no claim about native work or other batches |
| EntryNotCurrent / BatchMismatch | Wrong next ordinal or incompatible original immutable request |
| PolicyMismatch / ScopeMismatch | Incompatible preserving policy or foreign receipt root/store scope |
| NotApplicable | No exact matching tombstone; a missing path, moved/live item or new generation is insufficient |
| PendingNativeRecovery | Original preparation exists; retain it and use its normal replay/recovery |
| Busy | Another remote operation owns this instance's gate; retry the same request |
| OperationCanceledException | Cancellation before commit; lookup after an ambiguous commit/result gap |
| InvalidDataException | Corrupt or inconsistent durable receipt, conflict or prefix; do not fabricate repair |
| NotSupportedException | Custom store lacks a required operation, or metadata exceeds the supported encoding budget |

Receipt metadata is bounded to one MiB, including its cursor and all fields; each text field is
limited to 32768 UTF-8 bytes. Budget failure rolls back the whole transaction. Storage errors
propagate and may leave an ambiguous commit: recover using the original request, never a new
identity. Receipts have no automatic expiry. Use one active owner per root/store and matching
core/SQLite package versions. Existing preview.11 schema-9 data needs no SQL rewrite or new
historical native witness; older binaries cannot interpret the new conflict reason.

Native controls cover files and empty directories, pending Deletes and real disposable backend
deletion followed by exact public ACK, later occupants, owner reopen and zero hydration. Real
subprocess termination covers both sides of the official SQLite commit. CI repeats the four
Delete/ACK controls as fresh ordinary users on x64 and ARM64, retaining original TRX, identities
and batch inputs/results. Package publication and downstream signed Host/S06 acceptance remain
separate release gates; this SDK result does not clear an application's received header.

## Distinct births at retired paths (CF-009)

A completed retirement does not give its path authority over a new remote identity. For a file or
empty-directory upsert with a distinct explicit `ItemId` and distinct opaque `RemoteId`, CfSharp
creates the requested successor, retaining the predecessor's original ID, remote ID, retired
revision, path and tombstone. The new native placeholder and live public row use the successor;
canonical path lookup returns that live row. Replaying the original completed birth or Delete
acknowledges its original batch without restoring or deleting a later generation.

An explicit ID incompatible with an existing remote identity, item identity or kind produces a
durable conflict. A live foreign placeholder or unmanaged occupant is preserved; a native object
that cannot be bound to original evidence remains retryable and unresolved. Processed conflicts
retain the existing safe-prefix contract: their cursor acknowledges a durable conflict, not a
successful birth. A retained conflict receipt distinguishes those outcomes during later replay.
A same-ID, same-remote-ID resurrection remains an intentional reuse of that identity. An upsert
without an ID reuses a matching remote identity; otherwise it allocates a new identity, including
when only a different remote identity's tombstone is known at that path.

Under the default local preservation policy, an upsert for a live tracked item whose path is
empty records a Move conflict. A local rename may already have moved the original placeholder
before its notification was journaled. An unresolved local observation at the upsert path or
associated with the item takes precedence as a Metadata conflict. The same observation protection
applies to both paths of a protected remote file or directory Move, even when the placeholder
still reports in sync.
After directory preparation, the first native move rechecks protection under the same lock the
feed uses to publish observations. A pending observation leaves the directory at the source and
records a `Metadata` conflict.
If a local rename already assigned the exact destination to another live item, replay verifies
that the original directory is still at its source and records a `PathCollision` conflict. Both
objects and the local `Move` entry remain available, and the remote batch advances past the conflict.

When pending local journal entries block a file move before preparation, CfSharp retains the
original native binding with the conflict if it can verify the source and its ancestors. After
restart, call `ResolveRemoteConflictAsync` with the same conflict ID and `KeepRemote` to complete
the move if the original file is still at the source and the retained evidence still matches.

If a pending observation, local journal entry, or out-of-sync placeholder blocks a move before
preparation and the conflict has no original native binding, both an inline `KeepRemote`
and resolution by conflict ID leave it unresolved. Reconcile the observed paths before issuing
a fresh move.

The remote directory rename uses the same native handle for source validation and mutation.
If the handle cannot authenticate the original directory's native binding, placeholder identity
and path, the entry remains retryable at the previous safe cursor.
If the host has examined both paths and elects to abandon an interrupted directory move,
call `ReconcileRemoteDirectoryMoveAsync(originalBatch, entryIndex)`. The call authenticates
the original batch and preparation, records a `RemoteDirectoryMoveReconciliationRequired`
conflict, and commits one entry of progress while retiring the active preparation. It preserves
the namespace, official item state, local journal, and any newer path-pair index. The result
does not certify native success. `KeepRemote` cannot perform the move from this conflict.
Start and acknowledge a fresh full rescan to resume local journal delivery. Use ordinary
replay when the original move can still be completed.
Directory preparation also retains the destination parent's native identity. Replay checks it
before recovery and holds the parent through rename and projection. The same parent evidence
is used for explicit resolution if the move becomes a conflict. A legacy preparation without
parent evidence can finish an already-proven rename, or issue a pending rename into its proven
sync root. A still-unmoved legacy entry targeting a nested directory records a
`DirectoryMoveRecoveryUnavailable` conflict, which the application can reconcile and dismiss.
If the prepared destination parent is missing or has been replaced, including by an ordinary
file, replay can settle the
entry as `PathCollision` once it verifies the original directory is still at its source and
its move has no completion receipt. The conflict retains the original parent evidence for
`KeepRemote`. The batch advances and no longer blocks full-rescan acknowledgement.
Directory preparation retains the original proof, preservation option, and any inline `KeepRemote`
authorization for that batch entry. Replay rejects a changed preservation option before moving
the directory or advancing the cursor. A legacy preparation containing only a proof supports
protected replay. A newer preparation for the same path pair leaves the original batch proof intact.
A distinct directory with the same cloud identity cannot satisfy the original native binding.
When the original directory is still at its exact source and has lost in-sync status, a
protected move records a `Move` conflict and advances the batch, including when the feed
is stopped. The conflict retains the original proof. An explicit `KeepRemote` uses it to
verify the original directory before moving it.
Dismissal retires the path-pair index if it still selects the conflict's unfinished
preparation. It preserves the immutable proof and any index for a completed move or
another preparation, so later local renames can use the appropriate directory binding.
If the directory preparation exceeds its encoding limits or the filesystem cannot provide
recovery evidence, the batch records a `DirectoryMoveRecoveryUnavailable` conflict and
continues. `KeepRemote` leaves this conflict unresolved. Reconcile the current native and
durable namespace, then use `DismissRemoteConflictAsync`. If a remote move is still needed,
issue a new batch once the operation can be prepared. The manifest limit is 64 MiB, and
individual paths also have a bounded UTF-8 representation.

Before native creation, a versioned intent retains the complete original change fingerprint,
requested identity, root/store scope, parent object bindings and preservation policy.
New batch intents also retain the immutable batch fingerprint and entry ordinal. Replay and
explicit reconciliation require that original entry, including for inline conflict resolutions.
Older preparations remain readable with their original single-change evidence.
Pending preparations reserve their item ID and remote ID across changes and batches. A new
birth sharing either key remains retryable at its previous cursor until the original
preparation is settled. The check also runs before Windows creation for an existing intent.
After explicit reconciliation, the archived identity protection still prevents duplicate births.
The first protected native creation checks the target again for local observations that committed
after preparation. A pending observation at an empty target records a `Metadata` conflict.
Before the first protected attempt, a `Created` notification at the prepared path retains an
unbound `Create` and path protection. A rename arriving at the target also retains an unbound
`Move`, with both historical paths and the original operation ID.
A verified ordinary file, directory or unrelated cloud placeholder at an observed target also
records a `Metadata` conflict. A placeholder must have both a different item ID and a different
remote ID.
If preparation proves the native call never started, a verified unrelated occupant also
settles the entry as a `PathCollision` when the feed has no local observation for the target.
The local object and journal remain available and the batch advances. Replay can restore older
`Created` and rename observations that were stored only as checkpoints.
Creation preparation records when the native call may start under either preservation policy.
If the preparation proves that the native call never started and replay verifies that a
retained parent was replaced, is missing, or is now an ordinary file, replay records a
`PathCollision` and retires the preparation. The batch advances while existing local items
remain untouched. A later explicit resolution can make a new decision for the current path.
If this attempt marker persists without the original native receipt, replay keeps the cursor at
the entry even when the target is empty. The object may have moved or been removed after creation.
An older preparation without an attempt marker or original receipt also leaves native creation
unresolved. Such a record cannot establish that Windows was never called. If the application
has independent evidence that the original native call was rejected before creating the object,
call `ConfirmLegacyRemoteCreationNotAppliedAsync` with the unchanged original change and replay
the original batch or conflict resolution. The confirmation only restores a replayable
preparation; the replay still verifies the original parent, target and local work. An empty
target alone is insufficient because the original object may have been moved. Full rescan
acknowledgement remains fenced until the replay settles the preparation. Local observations
alone cannot settle a creation whose native outcome is still unknown.
An empty path with a live row for the requested identity records a `Move` conflict, including when
replaying a preparation written by an older producer.
Conflict publication retires the preparation and preserves any journaled local observations.
The same record seals an inline KeepRemote/KeepBoth decision and its effective identity/path
against the original immutable request. Reopen reuses that authorization without rerunning the
resolver or allocating another copy identity. Preparation reserves the later native receipt's
encoding capacity before creating an object. Parent namespace guards cover creation and
projection. After native success, a separate durable native
receipt binds the actual file object, identity, kind, times and logical length before item
projection, together with the actual native attributes. Recovery compares this snapshot even
when Windows still reports InSync; an explicit authorization does not permit ignoring later
local journal changes. Preparation seals the original item's operation IDs, sequences, kinds,
creation times and payloads. Existing authorized work is retained without acknowledgement, but
later work leaves recovery unresolved. Local observations remain fenced after item projection
until the original outcome transaction consumes the preparation.
Retrying across owner reopen uses that original receipt, never a new path-derived ID.
A matching identity blob on another file object, a hard-link alias, changed parents or dirty
original object cannot substitute for that proof. Final outcome publication checks the original
native object and public projection inside the transaction before consuming the intent and
advancing progress. These operations do not read provider content.
Namespace read guards do not require DELETE permission on a newly created file or directory.

Cancellation before native mutation leaves no successful prefix. When a running call can establish
that it never invoked Windows, it can undo its own attempt marker before returning the error.
The same preparation remains replayable if Windows explicitly rejected creation without a create
USN, including a base-directory permission failure before processing any entry. The call still
reports the original native error and retains the preceding safe cursor.
After native success, receipt
and projection commits ignore cancellation; the caller may need to replay outcome publication.
Native creation and the state store are separate resources. A hard kill or lost native-receipt
commit can leave a placeholder without durable original-object proof. That gap remains unresolved,
even if its identity matches, instead of adopting a possibly substituted object or creating again.
The application can call `ReconcileRemoteCreationAsync(batch, entryIndex)` to close that entry as a
durable `RemoteCreationReconciliationRequired` conflict. The call is also applicable when the
attempt marker may have committed just before process exit and the native outcome is unknown.
If the native receipt is durable, the same call can close the entry after confirming that
the object, parent, or durable local state fails ordinary replay validation. This includes a
last-write time change on the original object. Closure archives the original receipt and
retires the creation echo ticket if projection committed. Use ordinary replay when those
checks still pass. A native query failure leaves the preparation available for retry.
If a junction or another unsupported reparse point obstructs the prepared parent chain or target,
explicit closure archives the preparation and protects its identities. The guarded path walk
stops at that component. This applies to attempted, receipted, and unstarted preparations.
An undecodable Cloud Files placeholder at the prepared target also permits explicit closure.
Closure preserves that object and protects the intended creation's item ID and remote ID.
Without an obstruction, an unstarted preparation requires retained identity protection
or verification that a placeholder at the prepared target shares its item ID or remote ID. Replay records a
verified overlap before reporting the retryable error, including when the target's parent
has been replaced. That evidence still permits explicit
closure after the occupant moves, and replay retains the original safe cursor until closure.
Explicit closure preserves the occupant and its identity. Use ordinary replay for an empty or
unrelated target when the preparation has no recorded overlap.
Explicit closure advances only the current entry and leaves native objects, official rows and the
local journal intact. The preparation is archived outside the active recovery fence. Archiving
checks for a placeholder sharing either identifier at the prepared path, including when the
original attempt has no receipt. A verified overlap protects both the intended and observed
item IDs and remote IDs from another native birth, including after conflict dismissal.
Repeat the unchanged call to read the durable prefix after an uncertain commit. Start a fresh
full-rescan boundary after closing the entry and acknowledge it when filesystem reconciliation is complete.
For an interrupted standalone `KeepRemote` or `KeepBoth` creation, use
`DismissRemoteConflictAsync` with the original conflict ID. Dismissal closes the creation
preparation and conflict together and preserves native objects. If creation may have run, a supported
obstruction blocks the path, or the target contains a verified placeholder sharing the prepared item ID
or remote ID, dismissal archives the preparation and retains its identity against another birth. A related placeholder
observed during a resolution retry continues to protect the identity if it moves before dismissal.
For a preparation from an older owner that already dismissed the conflict, call
`ReconcileRemoteCreationAsync` with the exact original batch and entry. It closes the retained
resolution at the already processed cursor. This covers a native receipt left by preview.16
after dismissal, whether the placeholder remains at the original path or has moved. A matching
conflict that is still open retains its preparation and can be handled by conflict ID.
Legacy confirmation can also leave an unstarted preparation eligible for closure when a
related placeholder occupies the target. After archiving a preparation, complete a fresh
full rescan before resuming local journal delivery.
The guards authenticate namespace objects; they do not claim atomic exclusion of arbitrary future
external metadata writes. Late path-only Delete notifications with a present successor require
reconciliation instead of tombstoning the successor. Old journal and ACK identities remain bound
to their original item IDs.

### Upgrade and already affected preview.7 stores

Schema 9 preserves valid old tombstones and allows their first distinct successor without changing
history. Legacy version-1 pending creation intents lack root/native provenance, and some contain
an identity inconsistent with their explicit change. They remain intact and fail with an
`InvalidDataException` in the failed entry; they are not silently upgraded into new proof.

A preview.7 store may already have acknowledged B's batch while A is live with B's remote metadata
and B's public row is absent. Migration does not undo that accepted history. Replaying an accepted
explicit upsert whose remote projection identifies another item throws `InvalidDataException`
before changing the stored fingerprint, cursor or projection. Legacy records do not reliably
separate that corruption from every historical conflict; incompatible legacy success remains
fenced and requires the caller to inspect its original conflict and application evidence.
This is a managed identity/provenance failure, not an invented Win32 error for a successful native call.

Keep the protected product namespace fenced. Retain the original immutable batches, native
placeholder identities/bindings, official identity-based rows, journal/ACK and application ownership
proof. Compare the requested ID with both the actual native identity and the public remote/item
projections. `AlreadyApplied` alone is not evidence of repair. Reconcile the true original and
successor ownership explicitly using supported SDK/application operations; do not erase tombstones,
rewrite accepted fingerprints, reinterpret private checkpoint payloads or adopt the predecessor ID
as a workaround. If original ownership cannot be restored safely, reconcile application state
first, then rebuild into a new caller-selected official store/root through supported APIs. This
may require replaying earlier work and does not by itself advance product cursors or prove Host
acceptance. Package publication and downstream locked-restore validation are separate release gates.
