#!/bin/sh
set -e

config=/tmp/livekit.yaml
printf %s "$LIVEKIT_CONFIG" > "$config"

node=$(sed -n 's/^[[:space:]]*node_ip:[[:space:]]*//p' "$config" | head -n 1)
case "$node" in
*[!0-9.]*)
    resolved=$(getent hosts "$node" | head -n 1 | cut -d ' ' -f 1)
    if [ -z "$resolved" ]; then
        echo "livekit node_ip '$node' is not an IP and did not resolve" >&2
        exit 1
    fi
    sed -i "s/^\([[:space:]]*node_ip:[[:space:]]*\)$node/\1$resolved/" "$config"
    echo "livekit node_ip '$node' resolved to $resolved" >&2
    ;;
esac

exec env -u LIVEKIT_CONFIG /livekit-server --config "$config"
