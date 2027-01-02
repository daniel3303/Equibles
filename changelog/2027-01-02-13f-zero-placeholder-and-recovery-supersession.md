### Fixed

- Accept a 13F restatement that declares zero table entries when every filed row is an explicit all-zero `000000000` placeholder, and keep a stale zero restatement from erasing a later filing's quarter. Recovery can close an untouched untracked intermediate amendment as superseded once a later verified restatement and the rest of that book's tail succeed.
