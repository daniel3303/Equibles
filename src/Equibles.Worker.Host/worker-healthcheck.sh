#!/bin/sh
# Docker HEALTHCHECK for the worker host.
#
# The worker writes "<pid> <counter>" to the heartbeat file on a timer. This probe
# compares that monotonic counter with its own state. File mtime is ignored so
# laptop sleep or `docker pause` does not look like a stall.
#
# A missing heartbeat never kills: the file is absent before the first beat and
# during shutdown. Docker ignores exit 1 during start-period, so exit 1 is safe.
#
# When the same PID keeps the same counter for WORKER_HEALTHCHECK_STALE_PROBES
# consecutive probes (default 20 × 30s ≈ 10 minutes), the probe SIGKILLs that
# PID so Compose `restart: unless-stopped` can start a fresh container.
# PID 1 is never killed: Linux ignores `kill -9 1` unless the container runs
# with an init process, and killing PID 1 is the wrong recovery path anyway.
#
# WORKER_HEARTBEAT_PATH, WORKER_HEALTHCHECK_STATE_PATH, and
# WORKER_HEALTHCHECK_STALE_PROBES exist for tests and tuning. They are not
# set in the default Compose environment.

set -eu

heartbeat="${WORKER_HEARTBEAT_PATH:-/dev/shm/worker-heartbeat}"
heartbeat_dir=$(dirname "$heartbeat")
state="${WORKER_HEALTHCHECK_STATE_PATH:-$heartbeat_dir/worker-healthcheck.state}"
threshold="${WORKER_HEALTHCHECK_STALE_PROBES:-20}"

is_positive_int() {
    case "$1" in
        '' | *[!0-9]*) return 1 ;;
        0) return 1 ;;
        *) return 0 ;;
    esac
}

is_non_negative_int() {
    case "$1" in
        '' | *[!0-9]*) return 1 ;;
        *) return 0 ;;
    esac
}

write_state() {
    tmp="${state}.tmp"
    printf '%s %s %s\n' "$1" "$2" "$3" >"$tmp"
    mv "$tmp" "$state"
}

log_diagnostic() {
    printf '%s\n' "$1" >&2
    if [ -w /proc/1/fd/2 ]; then
        printf '%s\n' "$1" >/proc/1/fd/2 || true
    fi
}

if ! is_positive_int "$threshold"; then
    threshold=20
fi

if [ ! -f "$heartbeat" ]; then
    exit 1
fi

pid=
counter=
# Word-splitting is intended: the file is "<pid> <counter>".
# shellcheck disable=SC2013
read -r pid counter _ <"$heartbeat" || exit 1

if ! is_positive_int "$pid" || ! is_non_negative_int "$counter"; then
    exit 1
fi

last_pid=
last_counter=
unchanged=0
if [ -f "$state" ]; then
    read -r last_pid last_counter unchanged _ <"$state" || true
    if ! is_positive_int "$last_pid" || ! is_non_negative_int "$last_counter" || ! is_non_negative_int "$unchanged"; then
        last_pid=
        last_counter=
        unchanged=0
    fi
fi

if [ -z "$last_pid" ] || [ "$pid" != "$last_pid" ] || [ "$counter" -gt "$last_counter" ]; then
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
    rm -f "$state" "${state}.tmp"
    exit 1
fi

if kill -0 "$pid" 2>/dev/null; then
    log_diagnostic "worker-healthcheck: heartbeat stalled at counter ${counter} for PID ${pid} after ${unchanged} unchanged probes; sending SIGKILL so the container can restart"
    rm -f "$state" "${state}.tmp"
    kill -9 "$pid"
    exit 1
fi

log_diagnostic "worker-healthcheck: heartbeat stalled at counter ${counter} for PID ${pid}, but that process is already gone"
rm -f "$state" "${state}.tmp"
exit 1
