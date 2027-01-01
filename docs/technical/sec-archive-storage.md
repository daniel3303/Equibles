# SEC archive storage

An explicit caller can register `AddSecArchiveStorage()` alongside the standard SEC and document
storage services, apply the database migration, and resolve `SecArchiveStorage` in a scope.
The standard worker setup has no caller for this entry point, for slices or for notification recovery.
`Run` works through a caller-owned checkpoint in one call. `RunSlice` advances a durable selection by
a small amount and gives way to live work ([below](#slices)).

```csharp
var selection = new SecArchiveSelection(
    ["1234567"],
    ["8-K"],
    new DateOnly(2024, 1, 1),
    new DateOnly(2024, 1, 31)
);
var state = new SecArchiveResumeState(savedCheckpoint);
var budget = new SecArchiveBudget(10, 20_000_000, 5_000_000);
var result = await storage.Run(selection, budget, state, cancellationToken);
var checkpoint = state.GetCheckpoint();
```

Persist the entire checkpoint in caller-owned state between invocations, including after a failure or
cancellation. Resume with the same CIKs, exact forms and inclusive filing dates, and a fresh budget.
The enumerator charges complete-submission attempts and decoded bytes. Its document-size cap applies
even with a larger remaining byte budget. Listing metadata and fresh listing verification follow the
enumerator's existing rules.

The report forms EDGAR has retired, 10-K405, 10-KSB and 10-QSB with their amendments, can be selected like
any other form. The filing scraper does not sync them by default.

Stored reports contribute financial facts only when the worker is told to read them, see
`ArchivedReportsPerCycle` in [Scrapers](scrapers.md).

`SecArchiveSelection.RequiredItemsByForm` restricts an exact form to filings whose listing states any
of the given item codes. A form without an entry has no item restriction. The codes come only from the
listing: a restricted form whose item list is absent or malformed is a reported gap, never a guess from
the document. A held document counts for a restricted form only while its stored item codes meet the
restriction too, because a reader that filters on them would not see it otherwise. `VerifyStorage` lists
one that does not in `ItemsDisagreeAccessions`, among the missing and unresolved ones, and changes
neither the document nor its codes. Every restriction is part of the checkpoint's identity, with the version of the filter
rules, so a changed selection never continues an old checkpoint.

The storage path resolves selected numeric filer CIKs to unique primary issuer CIKs, ignoring
padding. It filters restored alternate locators against the current selection before checking
storage or offering a download to the storage callback. A new archive document requires a matching
FILER block in the downloaded submission.
It uses the ordinary text normalizer, Markdown converter and file store, plus configured XBRL and
as-filed HTML capture from the in-hand submission. Linked assets are outside this run's request budget.
The filing date, calendar metadata and item codes come from the listing, with the ordinary fund cover
period fallback. Acceptance time comes from the submission header.

The pre-download check and `VerifyStorage` query committed file metadata in batches. Existing
documents count when retained content, the selected issuer, exact form, filing date and canonical
accession agree. An ordinary document must belong to a current listing locator. A committed
archive can also count when the listing moves to another selected CIK. Its provenance must match
the original selected issuer, form, filing date and accession. The move leaves the original
document and notification state in place. The check compares the stored byte length for database
and uncompressed media and verifies the checksum of compressed media. A legacy row can establish
its accession using an EDGAR archive URL with the same issuer CIK. Verification reports missing
or truncated content as a gap without replacing an existing row or changing its provenance.
Resuming a cached partial listing rechecks held accessions in batches. The enumerator can refill
a deleted document within the new budget, including when its accession precedes the cursor.

On PostgreSQL, live and archive writes for a canonical accession share a transaction lock.
The live save rechecks archive ownership for the same issuer before creating files. A departed
filer pass and its deferred retries check for ownership under any issuer. When an archive wins,
the live scraper records a skip and preserves its retry record. Archive
normalization, capture and media writes run before taking the lock. Only the winning save commits
file and document rows. Unreferenced blobs from an interrupted or losing write follow the media
store's usual cleanup. A malformed submission or one that yields no text returns
`StorageUnacknowledged` when storage has no retained match. Enumeration status and listing issues
describe the scope that EDGAR exposed.

## Slices

`RunSlice` keeps its progress in `SecArchiveProgress`, one row per caller scope and selection key. A
selection holds one CIK over one fixed window; a changed selection needs a key of its own.

```csharp
var result = await storage.RunSlice(
    new SecArchiveSliceRequest("my-worker", "1234567:2024-01", selection),
    cancellationToken
);
```

The host supplies the worker, the selections, their order, the budgets (`SecArchiveSliceOptions`), the
lease and the retry policy, and runs slices in a dependency injection scope of their own.
`SecArchiveProgressRepository.GetDue` lists the selections that are due and unclaimed. By default a
slice attempts one document, reads at most 64 MiB of decoded document bytes and sends at most 16
listing requests, which are counted apart from documents. A retry of a listing request counts like the
first attempt. A slice that spends the last one on a failed answer, or on a page that is gone, saves
where it is and is due again after the wait SEC asked for or the retry policy's, whichever is longer.

Each slice claims its row with a lease token, saves a versioned checkpoint after every directory,
page, document and recorded gap, and renews the lease with each save. A claim whose lease has run out
can be taken over, and every write by the earlier holder is then refused (`LeaseLost`). No database
transaction is open while SEC is read. When the host stops, a slice frees its claim and throws like any
cancelled call, whether or not the caller's token was cancelled, and records no failure. After a restart, completed pages are not requested again, and a
document that was committed before its checkpoint is found in storage instead of downloaded again. A
listing counts as fresh only after the final read of every page, which also reopens rows that changed
or appeared behind the cursor, and drops the gap of a row whose corrected listing the selection now
excludes. A selected or undecided filing that is gone from the listing stays reported. An unfinished verification older than seven days starts again.

A filing that cannot be stored is a gap in the checkpoint's ledger and never holds back a later one.
Failed downloads and writes are tried again with a growing delay, up to the policy's attempts. An
oversize document reopens under a larger budget. `Reopen` reads the listing again whatever the
schedule says, and gives every other gap a new attempt. The claim itself puts the selection back to
`Enumerating`, due at once, so a process that dies halfway leaves work for the next slice. The same
happens to a settled selection whose checkpoint is missing, unreadable or unfinished.

| Phase | Meaning |
| --- | --- |
| `Enumerating` | The listing or its documents are not finished. The selection is due now. |
| `RetryDue` | A failed filing or listing request, or a slice that failed as a whole, is due again at `NextAttemptAt`. |
| `EnumeratedWithGaps` | The listing is verified and some selected filings are not held: gaps, or filings known by association. |
| `AwaitingChunks` | Every selected filing is held, and some of the text is not chunked yet. |
| `Verified` | As above, with all held text chunked. |

The last three are settled: a later slice looks at storage and pending notifications without an SEC
request until the selection is reopened. While stored item codes disagree, that look is repeated after
the retry policy's longest delay. Each slice tries up to `MaxNotifications` pending notifications and
the next one goes on after them, so one that keeps failing or is locked does not hold back the others.
What a whole pass leaves pending is due again after the first retry delay. `VerifyStorage` lists selected, stored, association-only,
unresolved and unchunked accessions separately. Slices never write filing sync stamps, live ingest
retry records or issuer data.

### Live work comes first

`ISecArchiveWorkSignal` is one instance per process, registered by `AddSecArchiveStorage()` and used by
the filing scraper when present. It opens once a cycle's newly discovered companies have had their fresh
passes, before the reconciliation passes, and closes while later fresh filings are looked for and read,
from each new discovery, and when a cycle fails. A slice waits in place through live work for up to
`LongestPause`, then returns `Yielded` with its progress saved. It waits as long before it claims
anything, and returns `NotInitialized` when no fresh pass has completed since the process started. A full pass claims its issuer, and a
slice of that issuer stops at its next request or document. Live work never waits for a slice. The
signal follows event-driven discovery: a host without it, or without the scraper, calls
`CompleteInitialFreshPass()` itself, and every slice of a host that does neither returns
`NotInitialized` with a warning that says so.

Every request of a slice, retries and linked assets included, takes a slot of the shared SEC limiter only
while no live request waits for one. A second ceiling holds background requests to
`Sec:ArchiveRequestsPerSecond` (default 1) and `Sec:ArchiveMaxOutstandingRequests` (default 1). The rate
holds across concurrent slices of a process.

### Filings known by association

A submission header names registrants in several roles, and `SecSubmissionFilers.Parties` keeps each
block under its own: filer, filed by, subject company, issuer or reporting owner. A slice records them
in `SecSubmissionParty` from the submission it has downloaded, for any CIK, with the header's source and
digest, all of a header's parties or none. When the selected CIK appears only in a role other than filer, the filing is recorded as
association only. It creates no document, archive record, chunk or notification, never counts as held
content, keeps the selection from `Verified`, and is not downloaded again. A document already stored under another issuer keeps that owner.

## Archive notification recovery

A new document and its `SecArchiveDocument` row commit together. The archive row has a document
foreign key, a unique canonical accession and a nullable sent timestamp. After commit, the producer
sends `SecArchiveDocumentSaved` directly to the `sec-archive-document-saved` MassTransit queue.
The document ID is also the transport message ID on every send of this archive record.

Resolve `SecArchiveMessageSender` and explicitly call
`ReplayPending(selection, limit, accessions, afterAccession, cancellationToken)`. The optional
accession set narrows an exact CIK, form and date selection. Each call examines at most `limit`
pending records in accession order and attempts each at most once. Continue with
`LastExaminedAccession` to reach later records when an early send keeps failing. Start a new pass
without a cursor to revisit failures or records skipped while another caller held their lock.
CIKs passed to replay and verification use one to ten ASCII digits, including legitimate
zero padding. They must contain a nonzero digit.

A send failure leaves the row pending. If a process stops after the transport accepts a send and
before the row is marked sent, replay can send the same message ID again. A future consumer can
deduplicate on that ID. Storage verification establishes committed content. The sent timestamp
records transport acceptance observed by the producer.

## In-repo producers and readers

- `DocumentPersistenceService.Save` publishes `DocumentSaved` for standard saves. The archive
  storage path uses the shared document write and sends only `SecArchiveDocumentSaved`.
- `SecArchiveStorage` initiates the post-commit send, and `SecArchiveMessageSender` owns that send
  and explicit replay. Neither contract has a MassTransit consumer in this repository.
- The document processor reads persisted documents and chunks. Chunking selects ordinary pending rows
  in FIFO order. The worker drains live chunking and embedding first, then takes one archive
  document or embedding batch and checks for newly arrived live work. When the shared gate is
  busy, live chunking can still proceed. Archive embeddings use a separate cursor.
- `RagSearchTools`, `DocumentTextTools` and `DocumentKeywordScan` read persisted SEC documents
  or chunks, including archives. These readers use storage independently of either message
  contract.
- The live 10-K year-end fallback and departed-filer year-end reconciliation use live documents.
  The XBRL facts worker also selects live documents for extraction and co-registrant evidence.
  The Company Facts importer and its fiscal calendar evidence reader use live documents for
  filing-period anchors and captured calendar evidence. The insider trading plan worker selects
  live filings for its periodic disclosure scan.
- Automatic refetch passes for document normalization, as-filed HTML, item codes, XBRL recapture,
  and as-reported statements select ordinary documents. The archive run preserves issuer settings,
  filing sync state, and live ingest retry records.
