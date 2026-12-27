#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
[[ $(id -u) == 0 ]] || fail 'Run this command as root.'
[[ $# == 0 || ( $# == 2 && $1 == --server && -n $2 ) ]] || fail 'Usage: sudo bash change-server.sh [--server URL]'
bundle=$(cd -- "$(dirname -- "$0")" && pwd -P)
root=/opt/vigiloom/agent
conf=/etc/vigiloom
agent=$conf/agent.env
updater=$conf/updater.env
[[ -d $root && ! -L $root && -d $conf && ! -L $conf ]] || fail 'Vigiloom installation not found.'
for file in "$agent" "$updater"; do
    [[ -f $file && ! -L $file ]] || fail 'Missing or unexpected service configuration.'
done
systemctl cat vigiloom-agent.service vigiloom-updater.service >/dev/null || fail 'Restore the installed services first.'
exec {maintenance}>>"$root/repair.lock"
flock -n "$maintenance" || fail 'Another installation maintenance operation is running.'

setting() {
    local -a lines
    mapfile -t lines < <(grep "^$2=" "$1")
    [[ ${#lines[@]} == 1 && -n ${lines[0]#*=} ]] || fail "Missing or ambiguous setting: $2"
    printf '%s' "${lines[0]#*=}"
}
old=$(setting "$agent" Vigiloom__Agent__Server)
other=$(setting "$updater" Vigiloom__Updater__Server)
[[ ${old%/} == "${other%/}" ]] || fail 'Agent and Updater server settings disagree.'
device=$(setting "$updater" Vigiloom__Updater__DeviceId)
state=$(setting "$agent" Vigiloom__Agent__StateDirectory)
verify=$(setting "$agent" VIGILOOM_AGENT_VERIFY_CERTIFICATE)
other_verify=$(setting "$updater" VIGILOOM_AGENT_VERIFY_CERTIFICATE)
[[ $verify == "$other_verify" && ( $verify == true || $verify == false ) ]] || fail 'Check the certificate settings for both services.'
printf 'Current Vigiloom server: %s\n' "$old"
server=${2:-}
if [[ -z $server ]]; then read -r -p 'New Vigiloom server URL: ' server; fi
[[ ( $server == http://?* || $server == https://?* ) && $server != *[!a-zA-Z0-9._~:/%\[\]-]* ]] || fail 'Enter an HTTP or HTTPS URL without credentials, query, fragment, or whitespace.'
[[ $verify == false || $server == https://* ]] || fail 'Certificate verification requires HTTPS.'
[[ $verify == true ]] || echo 'Warning: the Agent will authenticate to the supplied URL without verifying the Gateway certificate.' >&2
command -v runuser >/dev/null || fail 'The runuser command is required.'

stage=$(mktemp -d "$root/.change-server.XXXXXXXX")
rollback=0
changed=0
agent_running=0
updater_running=0
systemctl is-active --quiet vigiloom-agent.service && agent_running=1
systemctl is-active --quiet vigiloom-updater.service && updater_running=1

change_identity() {
    runuser -u vigiloom-agent -- env Vigiloom__Agent__Server="$old" Vigiloom__Agent__StateDirectory="$state" \
        VIGILOOM_AGENT_VERIFY_CERTIFICATE="$verify" "$helper" change-server "$1" "$server" "$device"
}
cleanup() {
    local status=$?
    trap - EXIT
    if (( rollback )); then
        echo 'Server change failed. Restoring the previous configuration.' >&2
        systemctl stop vigiloom-updater.service vigiloom-agent.service
        if (( changed )); then
            cp -p -- "$stage/agent.env" "$agent"
            cp -p -- "$stage/updater.env" "$updater"
            change_identity restore || fail 'Identity rollback failed. Services remain stopped.'
        fi
        if (( updater_running )); then systemctl start vigiloom-updater.service; fi
        if (( agent_running )); then systemctl start vigiloom-agent.service; fi
    fi
    rm -rf -- "$stage"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 1' INT TERM
if [[ $bundle == /opt/vigiloom/agent-tools ]]; then
    helper=$root/initial/Vigiloom.Agent
else
    cp -R -- "$bundle/payload/agent" "$stage/payload"
    chmod -R u=rwX,go=rX "$stage/payload"
    helper=$stage/payload/Vigiloom.Agent
    chmod 0755 "$helper"
fi
chmod 0711 "$stage"
cd "$root"
runuser -u vigiloom-agent -- "$helper" check-runtime
cp -p -- "$agent" "$stage/agent.env"
cp -p -- "$updater" "$stage/updater.env"
rollback=1
systemctl stop vigiloom-updater.service
systemctl stop vigiloom-agent.service
echo 'Checking the registered Agent and device at the new Gateway...'
change_identity apply
changed=1
sed -i "s|^Vigiloom__Agent__Server=.*|Vigiloom__Agent__Server=$server|" "$agent"
sed -i "s|^Vigiloom__Updater__Server=.*|Vigiloom__Updater__Server=$server|" "$updater"
systemctl start vigiloom-updater.service
systemctl start vigiloom-agent.service
sleep 2
for service in vigiloom-updater.service vigiloom-agent.service; do systemctl is-active --quiet "$service"; done
rollback=0
printf 'Verified the existing identity. Agent and Updater are running with %s\n' "$server"
