#!/usr/bin/env bash
# Downloads Microsoft's Windows 365 screen-share embed script (not redistributed in this repository) and
# checks it against the pinned SHA-256 in container/screenshare-sdk.sha256. Run before local tests or builds.
set -euo pipefail
cd "$(dirname "$0")/.."
url="https://packages.global.cloudinferenceplatform.azure.com/screenshare-sdk/1.0.0/screenshare-embed.js"
want="$(cut -d' ' -f1 container/screenshare-sdk.sha256)"
tmp="$(mktemp)"; trap 'rm -f "$tmp"' EXIT
curl -fsSL "$url" -o "$tmp"
got="$(sha256sum "$tmp" | cut -d' ' -f1)"
[[ "$got" == "$want" ]] || { echo "screenshare-embed.js checksum mismatch: got $got, want $want" >&2; exit 1; }
mkdir -p src/wwwroot/vendor tests/fixtures
cp "$tmp" src/wwwroot/vendor/screenshare-embed-1.0.0.js
cp "$tmp" tests/fixtures/screenshare-embed-1.0.0.js
echo "screenshare-embed-1.0.0.js verified ($got)"
