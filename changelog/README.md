# Changes since the last release

Each user-visible change adds one file here, so two pull requests never edit the same lines of
[`CHANGELOG.md`](../CHANGELOG.md).

- Name it `YYYY-MM-DD-<short-slug>.md`, with the date you open the pull request.
- Start it with the section it belongs to (`### Added`, `### Changed`, `### Deprecated`, `### Removed`, `### Fixed` or
  `### Security`), then one bullet per change:

  ```markdown
  ### Fixed

  - Keep a series importing after its publisher renames it.
  ```

The in-app changelog page shows these files under Unreleased. A release moves them into `CHANGELOG.md` under its version
and deletes them.
