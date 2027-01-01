### Added

- **Holdings**: many changes of CUSIP can now be followed by one replay of the 13F archives instead of a rescan filing by
  filing. While such a batch is open, the rescans it caused wait; closing it starts the replay. A batch that is not
  finished within its time limit releases them and reports an error. Nothing starts a batch yet.
