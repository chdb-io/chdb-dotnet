#!/bin/bash
set -eo pipefail

determine_platform() {
    case "$(uname -s)" in
        Linux)
            if [[ $(uname -m) == "aarch64" ]]; then
                echo "linux-aarch64"
            else
                echo "linux-x86_64"
            fi
            ;;
        Darwin)
            if [[ $(uname -m) == "arm64" ]]; then
                echo "macos-arm64"
            else
                echo "macos-x86_64"
            fi
            ;;
        MINGW*|MSYS*|CYGWIN*) # Git Bash
            echo "windows-x86_64"
            ;;
        *)
            echo "Unsupported platform"
            exit 1
            ;;
    esac
}

# libchdb binaries are built in chdb-io/chdb-core and versioned after ClickHouse.
# Without an explicit version, take the release Directory.Build.props pins as
# ChdbVersion: the packages are versioned after it and the tests expect it.
REPO="chdb-io/chdb-core"

# unauthenticated github api requests are rate-limited (fails on shared CI runner
# IPs), so authenticate with GITHUB_TOKEN when available
CURL_AUTH=()
if [ -n "$GITHUB_TOKEN" ]; then
    CURL_AUTH=(--header "Authorization: Bearer $GITHUB_TOKEN")
fi

# the latest stable (non-prerelease) release which contains the libchdb tarball
# for the requested platform
determine_latest_release() {
    local response tags tag url
    response=$(curl --silent "${CURL_AUTH[@]}" "https://api.github.com/repos/$REPO/releases?per_page=30")
    tags=$(echo "$response" \
        | grep -E '"(tag_name|prerelease)":' \
        | sed -E 's/.*"tag_name": "([^"]+)".*/\1/; s/.*"prerelease": (true|false).*/\1/' \
        | paste - - | awk '$2 == "false" { print $1 }')
    if [ -z "$tags" ]; then
        echo "Could not list releases of $REPO (rate limited?): $response" >&2
    fi
    for tag in $tags; do
        url="https://github.com/$REPO/releases/download/$tag/$PLATFORM-libchdb.tar.gz"
        if [ "$(curl --silent --head --location --output /dev/null --write-out '%{http_code}' "$url")" = "200" ]; then
            echo "$tag"
            return
        fi
    done
}

determine_pinned_release() {
    sed -n 's:.*<ChdbVersion>\(.*\)</ChdbVersion>.*:v\1:p' "$(dirname "$0")/Directory.Build.props"
}

PLATFORM=${2:-$(determine_platform)}
RELEASE=${1:-$(determine_pinned_release)}

if [ -z "$RELEASE" ]; then
    echo "No ChdbVersion found in Directory.Build.props"
    exit 1
fi

case "$PLATFORM" in
    windows-*) LIB=libchdb.dll ;;
    *) LIB=libchdb.so ;;
esac

# Notify if selected release is not the latest
LATEST_RELEASE=$(determine_latest_release)
if [ "$RELEASE" != "$LATEST_RELEASE" ]; then
    echo "Using version $RELEASE, while the latest stable version is $LATEST_RELEASE"
fi

# Download the file, untar into lib/<platform> and cleanup
DOWNLOAD_URL="https://github.com/$REPO/releases/download/$RELEASE/$PLATFORM-libchdb.tar.gz"
echo "Downloading $PLATFORM-libchdb.tar.gz from $DOWNLOAD_URL"
curl --fail -L -o libchdb.tar.gz "$DOWNLOAD_URL"
tar -xzf libchdb.tar.gz
mkdir -p "lib/$PLATFORM"
mv "$LIB" "lib/$PLATFORM/$LIB"
chmod +x "lib/$PLATFORM/$LIB"
# refresh mtime, otherwise CopyToOutputDirectory=PreserveNewest may keep a stale copy
touch "lib/$PLATFORM/$LIB"
rm -f libchdb.tar.gz
echo "Extracted to lib/$PLATFORM/$LIB"
