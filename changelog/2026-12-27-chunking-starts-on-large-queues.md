### Fixed

- Start cutting filings into searchable passages at once when many documents are waiting. The worker used to check every waiting document for passages made by older versions before each batch, which could take minutes on a large database and kept new filings out of search. It now checks only the documents of the current batch.
