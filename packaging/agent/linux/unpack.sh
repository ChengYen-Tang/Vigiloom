#!/usr/bin/env bash
# Called with a newly created private staging directory.
expand_agent_payload() {
    local bundle=$1 stage=$2
    local -a archives=("$bundle"/agent-linux-x64*.zip)
    if (( ${#archives[@]} != 1 )) || [[ ! -f ${archives[0]} || ! ${archives[0]##*/} =~ ^agent-linux-x64(-compat)?\.zip$ ]]; then
        printf '%s\n' 'Expected one Agent update ZIP in the installer.' >&2
        return 1
    fi
    env -u UNZIP -u UNZIPOPT "$bundle/unpack/unzip" -q -n "${archives[0]}" -d "$stage/agent"
    mv -- "$stage/agent/updater" "$stage/updater"
    chmod 0755 "$stage/agent/Vigiloom.Agent" "$stage/updater/Vigiloom.Updater" "$stage/agent/tools/yara" "$stage/agent/tools/ss"
}
