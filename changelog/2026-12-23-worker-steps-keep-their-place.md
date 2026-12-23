### Fixed

- Let a restart continue the 13F holdings cycle where it stopped instead of starting it again. The cycle runs as a stored round of steps in the order it always had (`WorkerStepLedger`, `BaseScraperWorker.RunSteps`, nine nullable columns on `BackfillState`); the bulk walk and both value repairs resume at their last stored piece. A step that fails is tried three times; then the steps that read its output are left out of that round and the others run. Only the process that loaded the round last can write it.
