#!/usr/bin/env bash
set -euo pipefail

BASE_URL="${BASE_URL:-http://127.0.0.1:8080}"

echo "=== SSE Streaming Demo ==="
curl -N -sS -X POST "${BASE_URL}/api/v1/chat/completions" \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Hello streaming gateway"}],"stream":true}'
echo ""
echo "=== Fallback Demo (primary 429 -> secondary) ==="
curl -i -sS -X POST "${BASE_URL}/api/v1/chat/completions" \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user","content":"Test fallback"}],"simulatePrimaryFailure":true}' | head -n 20
echo ""
