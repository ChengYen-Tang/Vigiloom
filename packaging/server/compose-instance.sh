#!/bin/bash
# Bash preserves .NET discovery variables whose service names contain hyphens.
# The container hostname changes on recreation. Docker DNS also publishes the
# Compose project/service/replica name, which survives replacement of a replica.
if [ -z "${Vigiloom__SelfTelemetry__InstanceId:-}" ]; then
    for address in $(hostname -i); do
        name=$(getent -s dns hosts "$address" | awk 'NR == 1 {print $2}')
        replica=${name%%.*}
        case "$replica" in
            "$VIGILOOM_COMPOSE_PROJECT"-*-*)
                case "${replica##*-}" in
                    ''|*[!0-9]*) continue ;;
                esac
                export Vigiloom__SelfTelemetry__InstanceId="$replica"
                break
                ;;
        esac
    done
    if [ -z "${Vigiloom__SelfTelemetry__InstanceId:-}" ]; then
        echo "Could not resolve this Compose replica in Docker DNS; Self telemetry will use the container identity." >&2
    fi
fi
exec "$@"
