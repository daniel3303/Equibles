### Added

- `Document.ChunkerVersion` names the chunker that cut a document's search passages, and a paced pass (`ChunkReplayWorker`, settings under `ChunkReplay`) holds the stored passages of older documents against the ones it cuts today. Passages that say what the text does not, such as table cells run together, are replaced; a document keeps its old passages until the new ones commit. Passages that are only cut elsewhere wait for `ChunkReplay:ReplaceOtherCuts`. `ChunkedAt` stays as it was, and the pass waits while new text is to be chunked or embeddings are behind.

### Fixed

- A search by company, date or fund, or by meaning, names the passages it will show before it reads them. When a document's passages were replaced in between, its matches were missing from the answer. Such a search now ranks again, at most twice.
