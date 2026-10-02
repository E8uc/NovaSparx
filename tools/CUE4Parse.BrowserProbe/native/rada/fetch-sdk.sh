#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
SDK="$HERE/SDK"
COMMIT="d8cb6d28fa6ddd650a2ff7af132dab6a72a7ecce"

if [[ -f "$SDK/Include/rada_decode.h" && -f "$SDK/Src/RadAudio/radaudio_decoder.c" ]]; then
  exit 0
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

curl -fsSL "https://codeload.github.com/emacser0/UnrealRuntimeSources/tar.gz/$COMMIT" -o "$TMP/rada.tar.gz"
tar -xzf "$TMP/rada.tar.gz" -C "$TMP"

SRC="$TMP/UnrealRuntimeSources-$COMMIT/RadAudioCodec/SDK"
test -f "$SRC/Include/rada_decode.h"
test -f "$SRC/Src/RadAudio/radaudio_decoder.c"

rm -rf "$SDK"
cp -R "$SRC" "$SDK"
