#!/usr/bin/env bash
set -euo pipefail
umask 022
fail() { printf '%s\n' "$1" >&2; exit 1; }

# During a fresh install the account is created after the runtime checks.
# An upgrade runs this script after switching the running Agent.
if getent passwd vigiloom-agent >/dev/null && journal_group=$(getent group systemd-journal); then
    if ! id -nG vigiloom-agent | grep -qw systemd-journal; then
        usermod -aG systemd-journal vigiloom-agent
    fi
    if [[ ${1:-} != --journal-only ]]; then
        pid=$(systemctl show --property=MainPID --value vigiloom-agent.service)
        gid=$(cut -d: -f3 <<< "$journal_group")
        if [[ $pid =~ ^[1-9][0-9]*$ && -r /proc/$pid/status ]] &&
            ! grep -Eq "^Groups:.*[[:space:]]$gid([[:space:]]|$)" "/proc/$pid/status"; then
            systemctl try-restart vigiloom-agent.service
        fi
    fi
fi
if [[ ${1:-} == --journal-only ]]; then exit 0; fi

# The installer supplies its staging path. Updater maintenance uses the active release.
agent_root=${1:-/opt/vigiloom/agent/current}
yara="$agent_root/tools/yara"
ss="$agent_root/tools/ss"
# A rollback can activate an older version that used locally installed tools.
if [[ ! -x $yara ]]; then yara=$(command -v yara || true); fi
if [[ ! -x $ss ]]; then ss=/usr/bin/ss; fi
[[ -x $yara ]] && "$yara" --version >/dev/null || fail 'Cannot run YARA. Check the Linux Agent bundle.'
[[ -x $ss ]] && "$ss" -V >/dev/null || fail 'Cannot run ss. Check the Linux Agent bundle.'
