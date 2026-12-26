#!/bin/bash
# Bash preserves .NET discovery variables whose service names contain hyphens.
# The container hostname changes on recreation. Docker DNS also publishes the
# Compose project/service/replica name, which survives replacement of a replica.
if [[ -n "${VIGILOOM_COMPOSE_PROJECT:-}" && -z "${Vigiloom__SelfTelemetry__InstanceId:-}" && "${Vigiloom__SelfTelemetry__Enabled,,}" != false ]]; then
    for attempt in {1..10}; do
        for address in $(hostname -i); do
            name=$(timeout 1 getent -s dns hosts "$address" | awk 'NR == 1 {print $2}')
            replica=${name%%.*}
            case "$replica" in
                "$VIGILOOM_COMPOSE_PROJECT"-*-*)
                    case "${replica##*-}" in
                        ''|*[!0-9]*) continue ;;
                    esac
                    export Vigiloom__SelfTelemetry__InstanceId="$replica"
                    break 2
                    ;;
            esac
        done
        if [ "$attempt" -lt 10 ]; then sleep 1; fi
    done
    if [ -z "${Vigiloom__SelfTelemetry__InstanceId:-}" ]; then
        export Vigiloom__SelfTelemetry__Enabled=false
        echo "Could not resolve this Compose replica in Docker DNS; Self telemetry is disabled for this run. Set Vigiloom__SelfTelemetry__InstanceId to a stable value or restart after Docker DNS recovers." >&2
    fi
fi
exec "$@"
