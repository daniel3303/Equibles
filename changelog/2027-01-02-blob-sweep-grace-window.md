### Fixed

- Keep a deleted file's bytes for the whole grace window (`BlobSweep:GraceHours`) on both the disk store and the bucket. The reconciliation no longer trashes an old blob whose deletion was queued inside the window, and a hash queued twice waits for its newest entry. A queued deletion never brings back a blob that is already trashed, and a check the database does not answer keeps the blob.
