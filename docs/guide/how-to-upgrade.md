# Upgrade to the latest release

Pull the latest Equibles code, rebuild your containers, and let database migrations apply themselves.

1. Decide if you want to upgrade now. Open [`CHANGELOG.md`](../../CHANGELOG.md) on GitHub (or in your local checkout after step 2) and read the entries between your current version and `main`; those since the last release are one file each in [`changelog/`](../../changelog). Equibles uses semantic versioning, so a major-version bump may include breaking changes — those are called out at the top of each release section.

2. From your `Equibles/` directory, pull the latest code:

   ```bash
   git pull
   ```

   If you've edited any tracked files locally (rare on a self-hosted deploy — `.env` is gitignored), commit or stash them first.

3. Rebuild and restart the stack in the background:

   ```bash
   docker compose up -d --build --remove-orphans
   ```

   The `--build` flag tells Compose to rebuild the `web`, `mcp`, and `worker` images from the new source. `--remove-orphans` retires services removed by an upgrade, including old optional worker variants. The `db` image is pulled in step 4 only if its tag changed.

   If you use an optional Compose file, include it in the upgrade command. For bundled embeddings, use `docker compose -f docker-compose.yml -f docker-compose.embedding.yml up -d --build --remove-orphans`; append `-f docker-compose.stealth.yml` too when both capabilities are enabled.

   The command replaces the containers, runs the `migrate` service, which applies the new version's database migrations, and starts the new `web`, `mcp`, and `worker` once it has succeeded. There is no time limit on it: most upgrades take seconds, but one that rebuilds a large table or index can take more than an hour, and the portal is offline until it ends.

   To keep the previous version running during a long migration, migrate as a step of its own before replacing it. First make sure that the previous version is not still migrating from its own start: `docker compose ps` must show `web` as `(healthy)`, which it turns only once its migrations have ended. While it says `(health: starting)` or `(unhealthy)`, wait. Then run:

   ```bash
   docker compose build
   docker compose run --rm migrate
   docker compose up -d --remove-orphans
   ```

   Your data is safe that way too, but the previous version's pages and scrapers can log errors while the tables change under them, and a migration that needs a table they are busy with can fail; run it again, or run `docker compose stop worker` first. If the migration fails, the previous version is still running.

4. Watch the migrations from another terminal:

   ```bash
   docker compose logs -f migrate
   ```

   (`docker compose run` prints the same lines itself.) It lists the pending migrations and then names each one as it starts and ends, such as `Applying migration 3 of 12: 20260518145124_AddSecFinancialFacts.` A line that stays for a long time is a migration still working on a large table; let it finish.

5. When it says `The database is up to date.` and the `up` command returns, the upgrade is complete.

6. Verify in your browser. Open `http://localhost:8080` and look at the footer or the **Status** page — the version banner should match the latest release tag. If the web portal had been showing an update-available banner before, it now disappears.

If a migration fails, the `up` command fails too and `web`, `mcp`, and `worker` stay stopped. Read `docker compose logs migrate`, fix the cause (a full disk, for example), and run the command again: it resumes at the migration that failed, and it is safe to run after an interruption.

If the cause cannot be fixed, or a container crashes after the upgrade, roll back by checking out the previous tag and running the same `docker compose up -d --build --remove-orphans` command. Example:

```bash
git checkout v0.4.2     # whatever tag you were on
docker compose up -d --build --remove-orphans
```

The database stays compatible with older versions as long as you don't re-apply incompatible migrations manually.

To skip the GitHub-Releases update banner entirely (useful on air-gapped deploys), set `CHECK_FOR_UPDATES=false` in your `.env` and recreate the web container.
