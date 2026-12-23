### Changed

- Read every fund's newest stored report again for its derivative contracts, newest first, one download at a time and behind all other SEC requests. The run stops at SEC's first refusal, and a report that cannot be read is no longer marked as read. Reports of multi-series trusts keep their derivatives too, and a contract worth zero stays a holding.
