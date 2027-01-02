### Added

- Restart a self-hosted worker whose thread pool or GC has stalled: the worker writes a heartbeat, the container health probe kills a confirmed stall, and Compose uses `init: true` with `restart: unless-stopped` so the stack comes back after that kill or a host reboot.
