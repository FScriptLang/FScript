#!/usr/bin/env bash
# Pinned SDK hashes from Microsoft's .NET release metadata.
set -euo pipefail
dest="$RUNNER_TEMP/dotnet"
mkdir -p "$dest"
archive=$(mktemp)
trap 'rm -f "$archive"' EXIT
while read -r version; do
  case "$version" in
    '') continue ;;
    11.0.101) digest=295c0ef8402bc44557afca3ec502aae5cff0fd3b0311e3aa617b15b04d5346bec039012c109fc27f116ab4db2b96f3af0846d72b38dfc5fd7d1aa2c0fc2d6c06 ;;
    *) echo "Unsupported SDK version $version" >&2; exit 1 ;;
  esac
  curl -fsSL --retry 3 --proto '=https' "https://builds.dotnet.microsoft.com/dotnet/Sdk/$version/dotnet-sdk-$version-linux-x64.tar.gz" -o "$archive"
  echo "$digest  $archive" | sha512sum -c -
  tar xzf "$archive" -C "$dest"
done <<< "${SDK_VERSIONS:-$(jq -r .sdk.version global.json)}"
echo "DOTNET_ROOT=$dest" >> "$GITHUB_ENV"
echo "$dest" >> "$GITHUB_PATH"
"$dest/dotnet" --list-sdks
