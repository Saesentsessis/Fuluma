#!/bin/bash
# Fuluma's Burst assembly dump: the global script (~/.claude/docs/scripts/burst_dump.sh) with this repository's project
# and runtime assembly. usage: burst_dump.sh <target> <platform> <out-dir> [job-name] (job defaults to SpotLightCullingJob)
#   x64:   X64_SSE2 Windows | X64_SSE4 Windows | AVX2 Windows
#   arm64: ARMV8A_AARCH64 Android
set -e
PROJECT="$(cd "$(dirname "$0")/../../../Fuluma" && pwd)"
exec bash "$HOME/.claude/docs/scripts/burst_dump.sh" "$PROJECT" Saesentsessis.Fuluma.Runtime "$1" "$2" "$3" "${4:-SpotLightCullingJob}"
