### Fixed

- Stop revisiting filers whose stored fund score is of an older calculation version in every scoring cycle. `FundScoringWorker` took the version from the stored score first, so a filer that can no longer be scored stayed due under its old score whatever its last visit said, and each worker restart starts a cycle. Such a score now counts as none, so the last visit decides: again after a week, or when a filing arrives. A current score that a visit could not renew is tried once a day instead of in every cycle.
- Record when a scoring round last went through its whole list and scored somebody, under the worker cycle `FundScoringManager.RoundName` names after calculation version, benchmark and window, so a stalled scoring can be told from a running one.
