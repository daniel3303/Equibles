### Changed

- Stop reporting an error when an exchange's previous-session file is late and the session settles whole from its kept closing file. The fallback is still logged and the market still shows its file as stale until the exchange's own file arrives. A partial, refused or failed fallback, and a session with no kept file, are reported as before.
