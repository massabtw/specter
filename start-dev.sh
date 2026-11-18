#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DAEMON_PID=""
WEB_PID=""

cleanup() {
  local exit_code=$?
  echo ""
  echo "[specter] Shutting down dev processes..."
  if [[ -n "${WEB_PID}" ]] && kill -0 "${WEB_PID}" 2>/dev/null; then
    kill "${WEB_PID}" 2>/dev/null || true
    wait "${WEB_PID}" 2>/dev/null || true
  fi
  if [[ -n "${DAEMON_PID}" ]] && kill -0 "${DAEMON_PID}" 2>/dev/null; then
    kill "${DAEMON_PID}" 2>/dev/null || true
    wait "${DAEMON_PID}" 2>/dev/null || true
  fi
  exit "${exit_code}"
}

trap cleanup EXIT INT TERM

if ! command -v dotnet >/dev/null 2>&1; then
  echo "[specter] Error: dotnet SDK 8.0+ is required." >&2
  exit 1
fi

if ! command -v npm >/dev/null 2>&1; then
  echo "[specter] Error: Node.js & npm are required." >&2
  exit 1
fi

if [[ ! -d "${ROOT_DIR}/web/node_modules" ]]; then
  echo "[specter] Installing web dependencies in web/..."
  (cd "${ROOT_DIR}/web" && npm install)
fi

export ASPNETCORE_URLS="${ASPNETCORE_URLS:-http://0.0.0.0:4400}"
export NEXT_PUBLIC_SPECTER_API_URL="${NEXT_PUBLIC_SPECTER_API_URL:-http://localhost:4400}"

echo "[specter] Starting Specter Daemon on ${ASPNETCORE_URLS}..."
(cd "${ROOT_DIR}" && dotnet run --project "${ROOT_DIR}/backend/Specter.Daemon.csproj") &
DAEMON_PID=$!

if command -v curl >/dev/null 2>&1; then
  echo "[specter] Waiting for daemon health endpoint (${NEXT_PUBLIC_SPECTER_API_URL}/health)..."
  for _ in $(seq 1 40); do
    if ! kill -0 "${DAEMON_PID}" 2>/dev/null; then
      echo "[specter] Daemon exited unexpectedly." >&2
      exit 1
    fi
    if curl -fsS "${NEXT_PUBLIC_SPECTER_API_URL}/health" >/dev/null 2>&1; then
      echo "[specter] Daemon is healthy."
      break
    fi
    sleep 1
  done
fi

echo "[specter] Starting Next.js 14 Studio on http://localhost:3000..."
(cd "${ROOT_DIR}/web" && npm run dev) &
WEB_PID=$!

echo "[specter] Studio: http://localhost:3000 | Daemon: ${NEXT_PUBLIC_SPECTER_API_URL}"
echo "[specter] Press Ctrl+C to stop both services."

wait -n "${DAEMON_PID}" "${WEB_PID}" 2>/dev/null || wait "${DAEMON_PID}" "${WEB_PID}"
