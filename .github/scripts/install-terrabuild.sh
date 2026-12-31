#!/usr/bin/env bash
# Use the guest HTTPS proxy for both metadata and downloads. Keep the token
# scoped to GitHub's API. Never forward it to a release asset redirect.
set -euo pipefail
api=repos/MagnusOpera/terrabuild/releases
if [[ "$VERSION" != latest ]]; then
  [[ "$VERSION" =~ ^v?[0-9]+\.[0-9]+\.[0-9]+(-next)?$ ]]
  release=$(gh api "$api/tags/v${VERSION#v}")
elif [[ "$PRERELEASE" == true ]]; then
  release=$(gh api "$api" --jq 'map(select(.draft == false))[0]')
else
  release=$(gh api "$api/latest")
fi
asset=$(jq -er '[.assets[] | select(.name | endswith("-linux-x64.zip"))] | select(length==1) | .[0]' <<< "$release")
url=$(jq -er .browser_download_url <<< "$asset")
digest=$(jq -er .digest <<< "$asset")
[[ "$url" == https://github.com/MagnusOpera/terrabuild/releases/download/* && "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]
dest=$(mktemp -d "$RUNNER_TEMP/terrabuild.XXXXXXXX")
curl --proto '=https' -fsSL --retry 3 "$url" -o "$dest/asset.zip"
echo "${digest#sha256:}  $dest/asset.zip" | sha256sum -c -
unzip -q "$dest/asset.zip" -d "$dest"
chmod +x "$dest/terrabuild"
echo "$dest" >> "$GITHUB_PATH"
