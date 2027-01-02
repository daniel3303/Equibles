#!/bin/sh
# Docker HEALTHCHECK for the worker host.
#
# The worker writes "<pid> <counter>" to the heartbeat file on a timer. This probe
# compares that monotonic counter with its own state. File mtime is ignored so
# laptop sleep or `docker pause` does not look like a stall.
#
# A missing or malformed heartbeat never kills: the file is absent before the
# first beat and during shutdown, and a bad line must not reuse stall history.
# Docker ignores exit 1 during start-period, so exit 1 is safe. Missing or
# malformed input also clears the probe state so a later valid beat starts over.
#
# When the same PID keeps the same counter for WORKER_HEALTHCHECK_STALE_PROBES
# consecutive probes (default 20 × 30s ≈ 10 minutes), the probe SIGKILLs that
# PID so Compose `restart: unless-stopped` can start a fresh container.
# PID 1 is never accepted or killed: `kill -9 1` is ignored without an init
# process, and `kill -9 00` would signal process group 0.
#
# WORKER_HEARTBEAT_PATH, WORKER_HEALTHCHECK_STATE_PATH, and
# WORKER_HEALTHCHECK_STALE_PROBES exist for tests and tuning. They are not
# set in the default Compose environment.

set -eu

heartbeat="${WORKER_HEARTBEAT_PATH:-/dev/shm/worker-heartbeat}"
heartbeat_dir=$(dirname "$heartbeat")
state="${WORKER_HEALTHCHECK_STATE_PATH:-$heartbeat_dir/worker-healthcheck.state}"
threshold="${WORKER_HEALTHCHECK_STALE_PROBES:-20}"

# Linux pid_max is at most 2^22; reject longer or larger values before kill.
max_pid=4194304

is_canonical_pid() {
    case "$1" in
        '' | *[!0-9]* | 0* | 1) return 1 ;;
    esac
    [ "${#1}" -le 7 ] || return 1
    [ "$1" -le "$max_pid" ]
}

is_canonical_counter() {
    case "$1" in
        0) return 0 ;;
        '' | *[!0-9]* | 0*) return 1 ;;
        *) return 0 ;;
    esac
}

is_canonical_unchanged() {
    case "$1" in
        0) return 0 ;;
        '' | *[!0-9]* | 0*) return 1 ;;
        *) return 0 ;;
    esac
}

write_state() {
    tmp="${state}.tmp"
    printf '%s %s %s\n' "$1" "$2" "$3" >"$tmp"
    mv "$tmp" "$state"
}

invalidate_state() {
    rm -f "$state" "${state}.tmp"
}

fail_unhealthy() {
    invalidate_state
    exit 1
}

log_diagnostic() {
    printf '%s\n' "$1" >&2
    if [ -w /proc/1/fd/2 ]; then
        printf '%s\n' "$1" >/proc/1/fd/2 || true
    fi
}

if ! is_canonical_counter "$threshold" || [ "$threshold" -eq 0 ]; then
    threshold=20
fi

if [ ! -f "$heartbeat" ]; then
    fail_unhealthy
fi

pid=
counter=
extra=
# Exactly two fields: "<pid> <counter>". A third field is malformed.
read -r pid counter extra <"$heartbeat" || fail_unhealthy

if [ -n "$extra" ] || ! is_canonical_pid "$pid" || ! is_canonical_counter "$counter"; then
    fail_unhealthy
fi

last_pid=
last_counter=
unchanged=0
if [ -f "$state" ]; then
    state_extra=
    read -r last_pid last_counter unchanged state_extra <"$state" || true
    if [ -n "$state_extra" ] || ! is_canonical_pid "$last_pid" || ! is_canonical_counter "$last_counter" || ! is_canonical_unchanged "$unchanged"; then
        last_pid=
        last_counter=
        unchanged=0
    fi
fi

# A stall is only the same PID and the same counter. Any other change, including
# a counter that went backwards after a restart, starts a new observation.
if [ -z "$last_pid" ] || [ "$pid" != "$last_pid" ] || [ "$counter" != "$last_counter" ]; then
    write_state "$pid" "$counter" 0
    exit 0
fi

unchanged=$((unchanged + 1))
write_state "$pid" "$counter" "$unchanged"

if [ "$unchanged" -lt "$threshold" ]; then
    exit 0
fi

# Confirmed stall: same PID, counter frozen for the full threshold.
if [ "$pid" -eq 1 ]; then
    log_diagnostic "worker-healthcheck: heartbeat stalled at counter ${counter} for PID 1; refusing to kill PID 1"
    invalidate_state
    exit 1
fi

if kill -0 "$pid" 2>/dev/null; then
    log_diagnostic "worker-healthcheck: heartbeat stalled at counter ${counter} for PID ${pid} after ${unchanged} unchanged probes; sending SIGKILL so the container can restart"
    invalidate_state
    kill -9 "$pid"
    exit 1
fi

log_diagnostic "worker-healthcheck: heartbeat stalled at counter ${counter} for PID ${pid}, but that process is already gone"
invalidate_state
exit 1
