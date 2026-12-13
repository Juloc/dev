#!/usr/bin/env bash
# Runs the tests of the SDK engine in a throwaway node container (node is not installed on the build machine). Marked with the chat label (C-08).
set -euo pipefail
cd "$(dirname "$0")"
exec devq nice -n 10 docker run --rm --label "agent.chat=${AGENT_CHAT:-dev-sdk}" -v "$PWD":/w:ro -w /w node:26 node --test test.mjs
