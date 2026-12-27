# ESEF retrieval recovery

- Keep original XHTML unchanged. An annual report whose figures copy passes the 50 MiB envelope limit is stored as a copy without page layout (`EsefSlimReport`), always beside its original; that copy is never shown as the page and never read for text. Every other envelope stays as captured, and compaction applies only to the retrieval copy.
- Before the existing 16 Mi-character conversion limit, oversized valid XHTML may shed a fixed set of layout declarations unused by normalization.
- Drop a leading byte-order mark before preparing the retrieval copy: UTF-8 decoding keeps it, and an XML reader refuses text that opens with one, so compaction and the streamed reader both refused such a report.
- Omit XHTML scripts only when directly inside the root XHTML head or body; viewer payloads are already excluded from Markdown.
- Refuse compaction when an XHTML script has another parent or contains child elements; financial facts, contexts and continuations may depend on that markup.
- Preserve all other text, elements, namespaces, table spans, all other attributes except the layout metadata below, and all remaining styles, including emphasis, alignment, visibility, color and text decoration.
- Flat numeric `rgb(...)` and `rgba(...)` values permit declaration splitting; preserve all other complex CSS attributes in full.
- Markup still past the limit never reaches the document conversion: `EsefStreamedText` writes its text while reading it forward, holding only the current line or table row, so memory does not grow with the report. It writes lines, headings, table captions and rows, and a drawing's words, skips the head, scripts and styles (a drawing's too), hidden elements and `ix:header`, and gives no text for markup an XML reader refuses or for text past the same limit; those stay empty by design.
- A retained original past the envelope limit is proven through its figures copy without layout, and its text is read from the original itself, never from the stored envelope.
- On `span` and `div`, unused nonempty class values become one neutral class; spans with such classes may clear their redundant id value. Preserve class-driven lists, math, footnotes, line blocks and code-language conventions.
- Keep nonempty class metadata: the Markdown reader uses its presence to preserve paragraph boundaries. Preserve anchor ids, classless-span ids, namespaced attributes and all other elements.
- Never return a text prefix or raise the conversion or retained-envelope limits; past them, stream instead.
- Retained JSON contributes only unqualified IFRS explanatory notes with matching issuer and report-period contexts; validate the envelope with the existing financial parser first.
- JSON notes are excerpts, never a reconstruction of the full visual report; context dates filter notes but never become invented source wording.
- A JSON report without eligible notes (reports before 2022 tag none) takes its text from the visual report: the index record whose JSON address is the stored one, exactly one, states the report, read through the same-origin client under its 160 MB ceiling. Its contexts must name only the issuer's LEI and a period ending on the stored one; another issuer fails the report, while a body past the ceiling or one an XML reader refuses settles empty. The importer reads it when it takes the JSON in place of the visual report, and the backfill reads at most four a batch. The JSON stays the source of facts.
- Convert each JSON note as an XHTML document, never as a bare piece: only a document keeps its XML empty elements empty, and an unclosed `<span/>` nests everything after it.
- Convert the complete selected markup within the existing limit; valid reports without eligible notes read their visual report and settle empty only when it gives no text, while malformed envelopes and failed conversions retain retries.
- Root-level note headings never replace the HTML or body container; preserve the sibling prose and table structure.
- Generation 6 replays captured inline ESEF documents below that generation, including readable reports, through the existing bounded normalization worker.
- Generation 7 rebuilds every empty ESEF report below it, inline or JSON, for the streamed text, generation 8 for reports opening with a byte-order mark, and generation 9 for JSON reports without notes, which read their visual report; readable reports are not replayed for any of them. Current SEC documents stay settled.
- Each JSON note converts on its own, a note past the limit streamed, so the notes together have no combined cap; a note past the limit that gives no text leaves the whole report empty by design, never part of its notes. A note holding no visible text at all (an empty paragraph the issuer tagged) is skipped; any other note that converts to nothing fails the report.
- Both cohorts require a retained envelope and fewer than five failed attempts; parked attempts remain visible and are not silently reset. Migrations `EsefEmptyReportAttemptsReset` and `EsefRebuildFailuresAttemptsReset` each gave reports below generation 7 their attempts back once, since their failures (the heading step's memory on nested spans, readable reports rebuilt empty) are fixed there.
- Annual inline reports prefer their retained original over older extraction copies that may omit stylesheets; general inline and JSON reports use their retained extraction envelope.
- Recheck original gzip bytes against the stored hash, physical length and expanded length; reject invalid originals instead of falling back to a lower-fidelity copy.
- Original annual reports must prove the stored LEI, annual period and publication cutoff through the shared envelope parser; preserve the existing 300 MiB original and 50 MiB envelope limits.
- Apply the existing strict inline annual proof, including declared reporting dates and nonconflicting facts with valid units; trailing-year figures never override a declared interim period.
- Keep namespace canonicalization in the financial validation copy; retrieval preserves source prefixes, QName values and processing instructions so CSS selectors and external-style guards retain their meaning.
- Source selection changes only derived text; original pointers, files and tagged facts remain unchanged.
- Replay replaces only changed derived text and clears its stale chunks transactionally; unchanged readable ESEF text keeps its chunks and only advances the normalization stamp.
- Never replace an already-normalized readable report with an empty body; retain its text and record the failed attempt even for a conversion-size refusal.
- Empty reports settle empty only when the streamed reader gives no text either; successful replays and new ESEF writers stamp the current generation (`Document.ContentBuilderVersion`).
- Retire the finite selection exceptions only after the eligible cohort below is empty, current writers stamp the current generation, and no older writers remain deployed.
- An empty cohort proves the conversion was retried; it does not prove every report became readable or any downstream extraction completed.

```sql
SELECT COUNT(*) AS eligible_esef_retrieval_replays
FROM "Document" d
JOIN "File" f ON f."Id" = d."ContentId"
WHERE d."DocumentType" IN ('EsefAnnualReport', 'EsefReport')
  AND (
    (d."XbrlType" = 0 AND d."NormalizedContentVersion" < 6)
    OR (d."NormalizedContentVersion" < 5 AND f."Size" = 0)
  )
  AND d."NormalizedContentAttempts" < 5
  AND d."XbrlStatus" = 1 -- Captured
  AND d."XbrlType" IN (0, 2) -- InlineIxbrl, JsonXbrl
  AND d."XbrlContentId" IS NOT NULL;
```

## Positioned prose

- A retained `DTRTextContainer` may reconstruct adjacent inline `div.t` lines before XBRL wrappers are removed; keep every other layout unchanged.
- Require at least three same-column lines with complete inline pixel coordinates, descending baselines, 4–40 pixel gaps and at most one pixel of gap variation.
- Inventory all positioned text, including nodes without the line class; keep competing baselines, tables, lists, headings, ended sentences, numeric rows and ambiguous positions separate.
- Require plain text lines with only the line marker and generated font classes; preserve XBRL, styled or semantic child elements without joining them.
- Decline stylesheets, nested positioning, coordinate overrides, explicit breaks and unsupported inline layout declarations.
- Continue only unfinished long prose into lowercase or currency-prefixed text; preserve its original child nodes with explicit line breaks inside one paragraph.
- Never cross an element wrapper, visible intervening node or page boundary; preserve every non-whitespace character and original source file.
- Generation 6 applies this conversion to retained inline reports through the normalization queue; envelopes missing layout evidence may remain unchanged.

## Stylesheet-positioned prose

- Valid XHTML with `.pf > .pc > .t` page lines may use an isolated, loader-free CSS cascade before the existing normalization steps; no fonts, images, scripts or external stylesheets are fetched.
- Limit this path to 8 Mi-characters of markup, 32 stylesheets, 1 Mi-character of stylesheet text and 20,000 active rules; refuse DTDs, processing instructions and XML nesting beyond 128 levels.
- Decode stylesheet XML entities before CSS parsing; refuse external, alternate, scoped and conditionally selected stylesheets, unsupported rules and generated text.
- Accept screen/all rules and ignore print-only rules; unknown media may only switch off text shadows or apply transparent text stroke.
- Require absolute pixel coordinates, a uniform positive scale, a left-bottom transform origin and unambiguous same-column baselines; reject transformed ancestors and unsupported positioning or visibility.
- Join at least three adjacent unfinished Latin prose lines with consistent fonts and spacing; reject bidirectional characters and ordering controls; retain original inline XBRL and harmless inline elements, words and explicit line breaks.
- Preserve tables, separate columns, short numeric cells, ended sentences, page boundaries and all uncertain layouts; unsupported reports continue through the existing normalizer unchanged.

## Inline XBRL prose continuations

- A complete, unique, forward `continuedAt` chain can reconnect an unfinished paragraph across adjacent narrative fragments before XBRL wrappers are removed.
- Require an escaped `ix:nonNumeric` fact with its declared Inline XBRL namespace, name and context; reject missing, duplicate, shared, cyclic, nested or backward continuation targets.
- Join only a trailing letter or hyphen into lowercase prose with no intervening content; retain every source character and the printed line break.
- Keep complete paragraphs, numeric boundaries, tables, lists, excluded content and uncertain chains separate; cap chains at 128 fragments and joined paragraphs at 8,000 characters.
- Both joined fragments must share the exact enclosing fact objects; keep unrelated nested fact, quotation and deletion scopes separate.
- Refuse hidden or semantically altered boundary text using bounded local CSS rules; conditional, external, malformed and unsupported styles preserve existing boundaries.
- This changes derived retrieval text only; preserve originals and tagged financial facts.
- The importer must retain the bounded stylesheet metadata in its retrieval input; replay never rewrites original documents, and downstream readers must independently validate changed text.

- Mixed-font positioned lines may reserve a vertical obstacle only when all existing geometry guards pass, every child retains the same font size and its line height stays bounded. Reserve twice the effective font height on both sides; preserve the line and never join it as prose.
