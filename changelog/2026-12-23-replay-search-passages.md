### Added

- `Document.ChunkerVersion` names the chunker that cut a document's search passages, and a paced pass (`ChunkReplayWorker`, settings under `ChunkReplay`) cuts the stored text of older ones again, newest filing first. A document keeps its old passages until the new ones commit, `ChunkedAt` stays as it was, and a document whose passages come out unchanged only gets the new version. The pass waits while new text is to be chunked or embeddings are behind. Cutting at table rows is version 1.
