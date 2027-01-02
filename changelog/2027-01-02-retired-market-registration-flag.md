### Changed

- Stop reading and writing the retired market registration flag. The database supplies a default for new registrations
  and preserves the flag for older workers during rolling upgrades.
