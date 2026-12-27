# Retained ESEF retrieval fixtures

- `glaston-2025-legacy-envelope.xhtml.gz` is the complete, unchanged retained extraction envelope from the [2025 annual report](https://www.oam.fi/cns-web/oam/viewAttachment.action?messageAttachmentId=340873), read on 2026-10-06.
- The earlier capture omitted stylesheet metadata and embedded media; the fixture is those exact stored bytes, including all remaining Inline XBRL facts and prose continuations.
- Gzip: 799,786 bytes, SHA-256 `4cf6823ed339e46502210ec80a7a452d464d332fa623c4be2af837bd6f0469f8`.
- Decompressed: 7,899,597 bytes, SHA-256 `4919e93a364d9c5ccabdcfc7eaaaea22981907d6c4805d3819f2e85692bb12cf`.
- The earlier normalized body was readable but split the issuer sentence from the facility amounts; replay joins the source-defined continuation without changing the retained envelope.
- Expected complete derived text: 584,638 bytes, SHA-256 `3adbf26bc784e81e71bf82adab8dc21544219ef480c613e9ca141d6189bff2f2`.

## FY2025 income presentations

The EDP and Galp JSON excerpts contain the consolidated annual facts and calculation arcs from
the filings named in each file. The accompanying archives retain the statement's presentation
and calculation links, referenced schema elements and English label resources from the
[EDP package](https://filings.xbrl.org/529900CLC3WDMGI9VH80/2025-12-31/ESEF/PT/2/529900CLC3WDMGI9VH80-2025-12-31.zip)
and [Galp package](https://filings.xbrl.org/2138003319Y7NM75FG53/2025-12-31/ESEF/PT/0/023179-2025-12-31.zip).
XML was reserialized after extracting those elements. Both sets include comprehensive income
to distinguish the profit or loss section from other parts of the filing.
