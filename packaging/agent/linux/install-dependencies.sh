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

# System packages are installed through the distribution's configured repositories.
packages=()
need_icu=0
if ! ldconfig -p 2>/dev/null | awk '/libicuuc[.]so[.][0-9]+ / { found=1 } END { exit !found }'; then
    need_icu=1
fi
need_yara=0
command -v yara >/dev/null || need_yara=1
need_iproute=0
[[ -x /usr/bin/ss ]] || need_iproute=1
if (( need_icu || need_yara || need_iproute )); then
    if command -v apt-get >/dev/null; then
        apt-get update
        if (( need_icu )); then
            icu_package=$(apt-cache search --names-only '^libicu[0-9]+$' | cut -d' ' -f1 | sort -V | tail -n1)
            [[ -n $icu_package ]] || fail 'No ICU runtime package was found in the configured repositories.'
            packages+=("$icu_package")
        fi
        if (( need_yara )); then packages+=(yara); fi
        if (( need_iproute )); then packages+=(iproute2); fi
        DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends "${packages[@]}"
    elif command -v dnf >/dev/null; then
        if (( need_icu )); then packages+=(libicu); fi
        if (( need_yara )); then packages+=(yara); fi
        if (( need_iproute )); then packages+=(iproute); fi
        dnf install -y "${packages[@]}"
    elif command -v zypper >/dev/null; then
        if (( need_icu )); then packages+=(libicu); fi
        if (( need_yara )); then packages+=(yara); fi
        if (( need_iproute )); then packages+=(iproute2); fi
        zypper --non-interactive install "${packages[@]}"
    elif command -v pacman >/dev/null; then
        if (( need_icu )); then packages+=(icu); fi
        if (( need_yara )); then packages+=(yara); fi
        if (( need_iproute )); then packages+=(iproute2); fi
        pacman -S --needed --noconfirm "${packages[@]}"
    else
        fail 'Install the ICU runtime, YARA CLI, and iproute tools from your distribution repositories, then run this installer again.'
    fi
fi
yara --version >/dev/null || fail 'The YARA CLI could not start.'
[[ -x /usr/bin/ss ]] || fail 'The iproute package does not provide /usr/bin/ss.'
