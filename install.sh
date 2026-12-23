#!/bin/sh
# Installs the newest SpecSmelter release binary for Linux or macOS.
#   curl -fsSL https://raw.githubusercontent.com/marklechtermann/specsmelter/main/install.sh | sh
# Options (environment):
#   SPECSMELTER_VERSION      tag to install, for example v0.1.0 (default: newest release, pre-releases included)
#   SPECSMELTER_INSTALL_DIR  target folder (default: ~/.local/bin)
set -eu

repo="marklechtermann/specsmelter"
install_dir="${SPECSMELTER_INSTALL_DIR:-$HOME/.local/bin}"

case "$(uname -s)" in
  Linux) os=linux ;;
  Darwin) os=osx ;;
  *) echo "Unsupported system: $(uname -s). Download a release from https://github.com/$repo/releases" >&2; exit 1 ;;
esac

case "$(uname -m)" in
  x86_64 | amd64) arch=x64 ;;
  aarch64 | arm64) arch=arm64 ;;
  *) echo "Unsupported CPU: $(uname -m)" >&2; exit 1 ;;
esac

rid="$os-$arch"
if [ "$rid" = "osx-x64" ]; then
  echo "There is no build for Intel Macs yet. Install the .NET tool instead (see README)." >&2
  exit 1
fi

tag="${SPECSMELTER_VERSION:-}"
if [ -z "$tag" ]; then
  tag=$(curl -fsSL "https://api.github.com/repos/$repo/releases?per_page=1" | sed -n 's/.*"tag_name": *"\([^"]*\)".*/\1/p' | head -n 1)
fi
if [ -z "$tag" ]; then
  echo "No release found for $repo." >&2
  exit 1
fi

version="${tag#v}"
archive="specsmelter-$version-$rid.tar.gz"
base="https://github.com/$repo/releases/download/$tag"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

echo "Downloading SpecSmelter $tag for $rid ..."
curl -fsSL -o "$tmp/$archive" "$base/$archive"
curl -fsSL -o "$tmp/SHA256SUMS.txt" "$base/SHA256SUMS.txt"

expected=$(grep " $archive\$" "$tmp/SHA256SUMS.txt" | cut -d ' ' -f 1)
if command -v sha256sum >/dev/null 2>&1; then
  actual=$(sha256sum "$tmp/$archive" | cut -d ' ' -f 1)
else
  actual=$(shasum -a 256 "$tmp/$archive" | cut -d ' ' -f 1)
fi
if [ -z "$expected" ] || [ "$expected" != "$actual" ]; then
  echo "Checksum mismatch for $archive." >&2
  exit 1
fi

mkdir -p "$tmp/unpacked" "$install_dir"
tar -xzf "$tmp/$archive" -C "$tmp/unpacked"
install -m 755 "$tmp/unpacked/specsmelter" "$install_dir/specsmelter"

echo "Installed $install_dir/specsmelter ($tag)."
case ":$PATH:" in
  *":$install_dir:"*) ;;
  *) echo "Add $install_dir to your PATH to run 'specsmelter'." ;;
esac
echo "Next: run 'specsmelter init' in the repository the factory should work on."
