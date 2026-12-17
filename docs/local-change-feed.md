# Local change feed

Windows attribute and security-descriptor notifications each use a separate NTFS extended native
subscription from data and name notifications, retaining the kernel's file ID and volume rather
than reopening the event's path to infer origin. An attribute-only or security-only change,
including a protected Access descriptor write, is delivered
as `CloudLocalChangeKind.MetadataUpdate` and stored as `CloudStateOperationKind.MetadataUpdate`.
Applications distinguish it from content work using the public kind before ACK; no private payload
or timestamp comparison is required. Directory metadata retains the same public classification.
Security notifications bypass provider echo suppression. The existing path and operation kind
cannot establish that a provider write caused an independently reported DACL change.

Attribute notifications follow the same identity validation, staging and reconciliation rules as
security observations and bypass path/kind suppression. Remote `MetadataUpdate` now defaults to
retaining possible echoes as unbound metadata observations behind a reconciliation fence. Automatic
suppression of remote metadata writes requires the explicit caller guarantee described in
[metadata echo coordination](metadata-echo-coordination.md). Security and data notifications bypass
that authorization as well. Windows can report an attribute
change during a rename without changing resident bytes. That observation remains metadata; the
independent last-write and creation-time subscription still reports conservative content
candidates, including same-length writes before, between or after successive renames. An attribute
record delivered after its path has moved or been replaced remains an unbound metadata observation
requiring reconciliation, rather than discovering a new object at the historical path.

Read-only hydration can also change Windows residency attributes. The feed omits one such
notification when it matches the provider session's successful transfer or data validation on
the same native file and revision, and the clean resident snapshot still agrees with the notice.
With `ValidationRequired`, the provider checks the file before and after a successful `ACK_DATA`
call. If the evidence is unavailable or the snapshot changed, the feed keeps the attribute observation
under the usual journal rules. Pending metadata can block an upsert with a `Metadata` conflict.
For a file upsert, that classification also requires an in-sync placeholder with zero locally
modified data. If the file is dirty or its content state cannot be confirmed, the upsert reports a
`Content` conflict even while the local content notification is still queued.
A `KeepRemote` decision for a file upsert's `Metadata` conflict repeats the content check before
applying the update, including when the application resolves the conflict later by ID. If the
check finds dirty content, the call returns a `Content` conflict and keeps the original record.

Size notifications have their own subscription because Windows can report a size change when
hydration increases physical allocation and leaves the logical length unchanged. A size notice
for a known file placeholder produces no content row when the native notice and the current
object agree on identity, logical length and in-sync state, and Windows reports only validated
data. This also applies while a remote create, move, or delete is pending. A placeholder can
become out of sync from an attribute edit, and a later write can change
the modified-data count before an older size notice is processed. An out-of-sync size notice
can bind only when the native record's last-write and change times still match the file and
Windows reports modified data. The provider session tracks `TRANSFER_DATA` and `ACK_DATA`
against the native file ID and logical length. If a notice could have come from a hydration in
its native read window, those timestamps and the current dirty data cannot establish a write.
The feed retains the notice as an unbound observation. Acknowledging a bound content operation
records its observation time for that item. An out-of-sync size notice whose native change time is at or before this
boundary remains unbound, since the modified data may belong to the acknowledged write even when
Windows reports identical timestamps. The feed checks matching native times again around the journal commit.
If the object was replaced, the captured and current states disagree, or modified data cannot be
confirmed, the feed retains an unbound observation and requires reconciliation. When a native add
precedes a size notice for the same ordinary file, the Windows source briefly waits for the ordered
Create notification before forwarding Size. Every deferred notice is forwarded, including when the
wait expires or the source shuts down. If no matching item was established, including when Create
was suppressed as a provider echo, the feed retains the Size notice as unbound and writes a path
marker. Protected remote creation and moves check the marker until reconciliation.
When a local rename arrives at a prepared remote destination and ownership cannot be projected
safely, the feed retains an unbound `Move` with the original operation ID and both historical
paths. The same commit protects both paths. After reconciliation, the observation can be paged
and acknowledged even if an endpoint now refers to a different namespace.
The feed holds the publication lock through binding and any retry that writes the unbound observation,
so prepared remote mutations waiting on it can see the marker before their native operation.
The ordered name subscription establishes ownership, including when Size arrives before a rename or
after an ordinary name disappears. A size notice for an
ordinary file can reuse an existing item ID only when its durable native file ID matches the
observed object. An acknowledgement can advance the stored remote revision independently of the
placeholder. The feed matches the placeholder's item ID and remote ID against the stored item,
then rechecks the native binding and complete native identity, including its revision, before
and after committing the journal row. A durable validation
receipt withholds the row from reads and acknowledgement until the second check. If the object
changed or the feed stopped during publication, reconciliation exposes the original operation
with the same ID and sequence and no item association. File-system startup recovers staged
observations before remote apply or feed startup. Recovery protects the observed path and the
item previously associated with the journal row, even if that item moved before restart. The
protection lasts until reconciliation, including for attribute edits that leave the placeholder in sync.
A size row rejected during live publication keeps the same protection for its observed path and
original item, including when a move commits between staging and final validation.
Remote application encountering a live
pending association returns a retryable entry and leaves its safe cursor at the previous durable
entry. Last-write notifications remain
independent, so a same-length local write overlapping hydration can still be read and acknowledged
separately.

For newly discovered ordinary files and directories, the feed also retains the native NTFS file
reference in the official item row. A later attribute record can bind to that exact object without
requiring a placeholder identity.

Truncating a resident placeholder can remove its cloud tag while preserving the NTFS file.
When CfSharp can verify the file during placeholder creation, conversion or upload confirmation,
it saves a fingerprint of the volume, sync root and file IDs together with the item ID and remote
ID in the same transaction as the item. After restart, an ordinary Size or attribute notification
can use that proof if the item row lacks a native file ID. The notification and the live object
must agree on file identity and placeholder state, and the feed rechecks the native binding
around publication. Multiple notifications from one write keep separate operation IDs and sequences.

The proof records the order of the binding within the runtime. A matching creation retry preserves
that boundary. Changing the remote ID retires the previous proof in the same transaction as the
item update, even if the item ID and NTFS file remain unchanged. Restoring an earlier remote ID
starts a new binding. A revision-only update keeps the current binding.
A notification can use the proof only when the earliest possible start of its native
read window follows the binding. Windows can buffer changes between reads, so the window includes
the preceding read. After a process restart the feed requires a fresh subscription under the new
store owner. A missing or overlapping window leaves the observation unresolved even if the NTFS ID
matches. Changing the system clock cannot reorder these boundaries.

When a running feed observes a regular file being converted through `ConvertToPlaceholderAsync`
or `ConfirmUploadedContentAsync`, CfSharp requests fresh Size and attribute reads after committing
the binding. This also applies when retrying a failed projection with the same conversion
request, even if the native identity already matches. Retrying preserves
the order of an existing binding. Both reads stay on their original directory handles.
Completed batches keep their original boundaries. This lets the first subsequent truncation use
the new binding without waiting for an unrelated notification or restarting the feed.

Refreshing both reads and draining queued observations share a single one-second wait budget.
The feed waits for notifications accepted through the refresh point without taking any of the
slots reserved by `BufferCapacity`. Later notifications can still use all available slots.
Cancellation or the upload confirmation deadline can end the wait earlier. The caller keeps the
committed result while the watcher completes outstanding work. If a write arrives before the
read window advances, the same conservative ordering check still applies.

`CloudLocalChange.Association` reports `Bound` for a row with an item ID and `Unresolved`
otherwise. Without durable evidence, including for older rows, a matching path cannot establish
ownership. A full rescan leaves the original observations intact. Reconcile unresolved rows
individually before acknowledging their operation IDs. A later write has its own operation ID.

Attribute inspection uses zero-access metadata handles with delete sharing, retaining neither item
nor ancestor handles across journal transactions. Facade operation ordering and store lifetime still apply.
A user can rename the object or its parent while persistence waits. The feed reopens and compares
the full native identity and physical path before binding, after staging, and inside the publication
transaction. A changed or replaced path retains the same operation ID as an unbound observation
requiring reconciliation. Native inspection during ordinary discovery also permits renames.
Attribute publication keeps its validation receipt atomically with the journal write and checks
identity again after that commit. Public pages and legacy batches withhold an unvalidated row, and
ACK rejects it; paging does not advance beyond it. Successful validation makes it eligible before
receipt cleanup, which is bookkeeping rather than a second publication boundary. If validation
fails, the original row is made unbound with the same ID and sequence and requires reconciliation.
A crash with the receipt still present recovers that same unbound row before startup completes.
Direct state-store readers must treat rows with outstanding validation receipts as provisional.
The feed requires the explicit `ICloudOperationJournalItemAssociationUpdates` capability on each
transaction's `Operations` repository before opening a source or recovering validation receipts.
This is a breaking change for custom feed stores. The base `UpdateAsync` contract still only
requires retry metadata and payload updates. See [custom journal migration](custom-journal-migration.md)
before enabling this feed version. SQLite already supports the new capability without a schema change.
Recovery also reads back the update before consuming evidence, rejecting a false capability claim
or changes to the original ID, sequence, payload or retry metadata. A full-rescan acknowledgement
cannot bypass an incomplete startup/recovery.

Before binding a security observation, the feed verifies its kernel ID against the existing durable
item and the current native placeholder identity, holding the object and ancestor namespace guards
through the journal transaction. Security observations never discover or rewrite an item row.
An absent path, replacement, untracked ordinary object, unavailable binding or denied guard remains
an unbound `MetadataUpdate` with a durable full-rescan fence. This also covers security records
delivered after a rename from the independent name subscription. The original path, kind and
operation ID survive restart; after explicit reconciliation, public pages expose that unbound
observation for acknowledgement. Earlier operations and replacement item rows remain unchanged.
When remote creation, move or deletion must be replayed, the feed also journals an unbound security
observation. Completing remote replay and acknowledging reconciliation clears the fence while the
journal entry remains available for individual acknowledgement.

The feed validates a security notification's historical path before checking the live namespace.
A valid relative path is retained when a junction already redirects it outside the root at delivery,
when a junction appears during guard acquisition or identity inspection, or when a native sharing
conflict prevents acquiring the ancestor lease. These observations remain unbound behind a durable
reconciliation fence. Recovery uses the retained path and kind, leaving pending echoes intact and
allowing independent notifications to continue through the same worker.

A cloud metadata query can fail while an object is reverting from placeholder to ordinary file,
including between the attribute query and `CfGetPlaceholderInfo`. This inspection uncertainty
requires reconciliation and does not stop the notification worker. The feed stages a bound
observation outside the journal. Only successful post-commit validation publishes its binding,
so concurrent consumers cannot read or acknowledge an unverified association. Failed validation
or restart with an unfinished receipt journals the same operation ID without an item association.
Later independent notifications continue to be journaled.

The extended metadata subscriptions require NTFS and Windows 10 version 1709 / Windows Server 2019
or later. Unsupported native subscription startup reports the original Windows failure. Overflow
or a recoverable subscription error requires reconciliation. A terminal metadata subscription
failure stops the feed, preserves the native error and fences the journal for the next feed.
If the next native read fails to start, the decoded batch is delivered before the terminal
notification. Disposal keeps metadata callbacks active until both native pumps exit, allowing the
feed to persist terminal loss even when shutdown overlaps its delivery.
Dispose and recreate the feed before acknowledging reconciliation. Disposal cancels pending native
I/O and observes its completion before releasing its buffer, event, directory handle and overlapped state.

The metadata observation is not a protected-operation success receipt or proof of a particular
callback. Failed, canceled and late security writes use the same classification. Content writes,
truncations and namespace changes still arrive independently, including same-length writes racing
with a security write. The feed does not consume a suppression ticket, erase a pending row, or
attribute a later object's data to an earlier Access operation. Generic ambiguous modifications
remain content candidates; loss/error on either subscription requires reconciliation.

All three subscriptions are started and disposed with the feed. Their observations are serialized into
the existing durable journal, preserving each retained ID, sequence and payload across restart.
Await `CloudLocalChangeFeed.StartAsync` before reading: it completes only after every subscription
has opened successfully. Startup failure propagates to that caller after releasing acquired source
resources and disposing the feed. Create a new feed before retrying; a failed startup never represents
a running watcher.
Cancellation or checkpoint-read failure before source opening does not write a new loss marker.
Once source startup has been attempted, partial subscription failure still requires that marker.
Cleanup failure does not replace the original startup exception or its native error code. Its
exception is available separately in `Exception.Data["CfSharp.LocalChangeFeed.StartupCleanupFailure"]`;
the `cfsharp.local-change-feed.startup-cleanup` diagnostic activity reports its type and HRESULT
without paths. If persisting the loss marker failed, keep the store open and retry disposal before
recreating the feed. A failing diagnostic listener cannot change the startup result.
The native source applies the same exception preservation when a later subscription fails after
an earlier one opened. Its cleanup failure is retained under
`Exception.Data["CfSharp.LocalChangeSource.StartupCleanupFailure"]` and the
`cfsharp.local-change-source.startup-cleanup` diagnostic activity. Source and feed cleanup failures
have separate keys; neither can replace the original subscription exception or native error code.
Across subscriptions, sequence order is the order observed by the feed, not a global Windows
transaction order. Existing retained ContentUpdate rows remain ContentUpdate: an upgrade cannot
infer their old cause or silently acknowledge/reclassify them. Schema, payload format, paging and
ACK contracts are unchanged. A feed that was stopped while Windows events occurred still requires
the application's existing reconciliation policy; no complete offline change history is implied.

The local change feed turns Windows directory notifications into an explicit, bounded application
queue. It is a coordination aid, not a lossless replacement for reconciliation.

An unavailable ordinary notification path, including access denied during attribute or link
inspection at either rename endpoint, durably requires full reconciliation. The feed keeps
processing other paths without inventing an item, consuming that path's echo record, or changing
its existing journal history. Applications must reconcile the affected namespace before clearing
the marker. A failure to persist the marker or other state-store work still fails the worker.

Disposal stops notification production and drains accepted events while the state store remains
open, including queue-tail renames during owner shutdown. If draining times out or fails, the feed
persists a full-rescan marker before canceling its worker. Persisting that fence can wait for an
active store transaction beyond the worker's `ShutdownTimeout`. If fence persistence fails, disposal
reports the failure, leaves the worker uncanceled, and retains the owner's store for a disposal retry;
the retry must complete the drain and persist the fence before the store is closed.

## Start one feed per sync root

```csharp
await using CloudLocalChangeFeed feed = fileSystem.CreateLocalChangeFeed();
await feed.StartAsync(cancellationToken);
```

Repeat the following step on the same feed. If an observation remains unresolved, retry once the
application has enough evidence to settle it.

```csharp
CloudLocalChangeBatch batch = await feed.ReadBatchAsync(cancellationToken);
if (batch.RequiresFullRescan)
{
    CloudLocalChangeRescan rescan = feed.BeginFullRescan();
    await ReconcileEntireSyncRootAndSaveResultAsync(fileSystem, cancellationToken);
    await feed.AcknowledgeFullRescanAsync(rescan, cancellationToken);
}
else
{
    foreach (CloudLocalChange change in batch.Changes)
    {
        if (change.ItemId is null)
        {
            if (!await TrySettleUnboundObservationAsync(change, cancellationToken))
            {
                break;
            }
        }
        else
        {
            await UploadLocalChangesAsync([change], cancellationToken);
        }

        await feed.AcknowledgeAsync([change.OperationId], cancellationToken);
    }
}
```

The feed normalizes paths relative to the sync root, pairs renames, and persists the ordered
journal with its watcher checkpoint in one transaction. Acknowledgement advances durable progress
for the operations the application has accepted.
After acknowledging a full rescan, read again. The original journal still includes unbound
observations and may include notifications caused by remote writes. In the example, the
application saves the reconciliation result before clearing the rescan requirement.
`TrySettleUnboundObservationAsync` uses that result to decide what the original operation
means. It can record a verified remote echo as handled, or process a verified local change
against the resolved object. It returns success only after recording the decision durably
for that `OperationId`. If the application cannot settle the observation, it remains pending.
Path normalization tolerates a file or ancestor disappearing between its existence and link
queries, as can happen when a queued notification names the old side of a rename. It does not
turn that transient absence into a stopped feed or invent native mutation success. Existing
link-boundary checks and native object/ancestry guards remain authoritative.
Background notification processing does not require pumping the synchronization context that
started the feed; loss persistence and shutdown drain continue independently of that context.

## Scan a finite backlog without acknowledging its head

Use typed scans when some pending changes cannot currently be dispatched. A scan captures the
highest pending sequence once; each page uses an exclusive lower bound and that inclusive upper
bound. Reads never ACK a deferred row, wait for a new event, or extend the scan with later writes.

```csharp
CloudLocalChangeScan scan = await feed.BeginScanAsync(cancellationToken);
long after = 0;
while (true)
{
    CloudLocalChangePage page = await feed.ReadPageAsync(scan, after, 4, cancellationToken);
    if (page.RequiresFullRescan)
    {
        // Stop dispatch. Replay pending remote creations, reconcile, explicitly acknowledge
        // the rescan, then begin a new scan from zero.
        break;
    }

    IReadOnlyList<Guid> acceptedIds = await DispatchEligibleChangesAsync(
        page.Changes, cancellationToken);
    // This application method returns only IDs whose meaning it durably accepted.
    await feed.AcknowledgeAsync(acceptedIds, cancellationToken);
    after = page.LastScannedSequence;
    if (!page.HasMore)
    {
        break;
    }
}
```

The page limit is 1 through 4096 and is independent of the legacy `BatchSize` (default 64).
Use `LastScannedSequence` directly, without adding one. ACKs between pages can leave sequence
gaps and can make the next page empty. Empty terminal pages return `ThroughSequence` immediately.
Restarting the feed or runtime invalidates old scans; create a new scan from zero against the same
durable store. `StoreScope` identifies the running feed lifetime, not a persisted database identity.
Scans and pages retain no transaction, reader, native handle, or file content.

Custom stores opt in by implementing `ICloudOperationJournalPaging` on `Operations`; unsupported
stores throw `NotSupportedException` for scans and retain the existing batch API. Invalid or foreign
journal payloads throw `CloudLocalChangeJournalException` with the original operation ID and
sequence, leaving the row pending. Consumers do not need private payload parsing or a copied queue.
Scheduling across roots and preserving dependencies between changes remain application concerns.
Keep a dependency view across pages before dispatching dependent moves/deletes. A deferred root
does not have to be ACKed to reach an independent later root. Completing this finite scan does not
accept deferred operations: begin the next cycle at zero, preserving those original IDs. Later writes
belong to the next captured boundary. Multiple consumers must coordinate dispatch and ACK ownership.

## Rescan is a normal state

A buffer overflow, watcher error, or ambiguous rename is reported as `RequiresFullRescan`. Stop
assuming that notifications are complete, enumerate the materialized local tree, reconcile it, and
acknowledge the rescan explicitly. Recursive operations never follow links or remote children.

Scans and legacy batches both withhold dispatchable changes while recovery is required, including
when a pending backlog already exists. Pending remote creation intents and their uncertain watcher
observations are checked in the same transaction as each page. Replay creation recovery before
acknowledging reconciliation. A loss received while the watcher worker waits for the store also
blocks pages immediately. Reading a page never clears recovery markers.

Legacy batch reads and scan capture retain loss already pending at entry or received during
the read, even when the worker commits the rescan marker before the reading transaction returns.
The original journal remains pending until explicitly acknowledged after reconciliation.
Paged reads validate the relative path of an unbound `Create` lexically after reconciliation.
The recorded creation can be read and acknowledged even if that historical path is now a junction.

An overflow/error or a full-rescan acknowledgement invalidates previously captured scans even
after the durable marker is cleared. Capture a full-rescan boundary immediately before reconciling
and pass it to `AcknowledgeFullRescanAsync`. New metadata evidence or a loss signal can
invalidate the boundary, requiring a new boundary and reconciliation before retrying. Receipts
from metadata calls still in flight when reconciliation starts remain pending.

For remote metadata, the overload without a boundary uses the first rescan requirement delivered
by a read since the previous acknowledgement. Later reads do not move that boundary. After a
stale acknowledgement, read a fresh rescan requirement before rescanning. Use an explicit
boundary when starting your own full rescan.

## Directory rename projection

Directory renames use retained library-captured native bindings and historical membership to
validate the target. Paths of the complete known subtree, its immutable move receipt, the new
formal Move operation, and the feed checkpoint commit together. Current revisions, tombstones,
and pending operations keep their original values. An old operation's paths and observation time
describe its historical event; projecting today's paths does not rewrite or acknowledge it.

Missing evidence, an unrelated target, unknown membership, or a delayed rename whose object has
already moved again retains an unresolved formal Move with a nullable item association and requires
full reconciliation. The feed never deletes an unrelated destination row to make a rename fit.
Explicit full-rescan acknowledgement clears the reconciliation fence while leaving those original
operations pending. Dispatch and acknowledge them only after their meaning has been accepted.
Native changes racing the transaction can require reconciliation even after its projection committed;
the committed operation retains its original ID and sequence. Native notifications remain advisory.

Renaming a directory, undoing that rename, and repeating the same path pair uses a new preparation
from the latest retained pre-rename provenance, including after runtime/store restart and for
case-only renames. The mutable path-pair index points to that new preparation; earlier proofs,
membership manifests, receipts, and journal rows remain unchanged. Duplicate completed observations
still replay the original preparation. An explicitly supplied historical proof cannot project a
later namespace transition using its old receipt.

For an existing partial projection, use the original source directory's `MoveToAsync` or the
prepared-proof recovery described in [placeholders](placeholders.md). A matching path or remote ID
alone cannot establish historical native ownership.

## Provider echoes

Provider-originated writes can be wrapped by `SuppressProviderEchoAsync` so they do not become
uploads. Hydration, pinning, and availability transitions are not local upload operations by
themselves.

For placeholder files, both manual content tickets and automatic file upsert tickets require an
in-sync placeholder with no modified data. A clean Size notification may leave a ticket active.
A subsequent local write with modified data still enters the journal. An ordinary file must
still exist at the notified path to match a manual content ticket. If the path has a tracked
owner, the ordinary file's native ID must also match the owner's stored file ID. If a rename
has already removed the path or a different file now occupies it, the feed retains the queued
content observation and then processes the rename in source order.

### Acknowledging uploaded snapshots

Each observed change has its own durable operation identifier, including repeated notifications for the same path. Acknowledge only the identifiers whose snapshots have completed uploading. An acknowledgement does not cover subsequent observations. Consumers must tolerate redundant uploads rather than assume pending events are coalesced.
