### Changed

- Docker Compose applies database migrations in a `migrate` service that the other services wait for. Upgrade with the
  usual command and follow the migrations with `docker compose logs -f migrate`, which names each one as it starts and
  ends. To keep the previous version running meanwhile, run `docker compose build` and
  `docker compose run --rm migrate` before that command.

### Fixed

- Keep a long database migration from failing a Docker Compose upgrade and leaving the worker and MCP server stopped;
  only a migration that really fails stops the deployment now.
- Finish an upgrade after its migration was interrupted during an index build, instead of failing on what the
  interrupted run left behind.
