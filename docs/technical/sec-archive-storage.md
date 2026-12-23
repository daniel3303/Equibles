# SEC archive storage

An explicit caller can register `AddSecArchiveStorage()` alongside the standard SEC and document
storage services, apply the database migration, and resolve `SecArchiveStorage` in a scope.
The standard worker setup has no caller for this entry point or its notification recovery.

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
