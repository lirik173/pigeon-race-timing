#!/usr/bin/env bash
# Runs every test project (tests/*/*.csproj) inside the .NET 10 SDK container, so the host needs Docker only.
# Works from Git Bash on Windows, macOS and Linux; the repository path may contain spaces.
set -euo pipefail

SDK_IMAGE="${SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}"
NUGET_VOLUME="${NUGET_VOLUME:-pigeon-nuget}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Docker Desktop on Windows needs a Windows path for bind mounts; Git Bash's `pwd -W` gives C:/... form.
HOST_ROOT="$(cd "$ROOT" && (pwd -W 2>/dev/null || pwd))"
# Stop Git Bash (MSYS) from rewriting container paths such as /src into C:/Program Files/Git/src.
export MSYS_NO_PATHCONV=1

echo "==> dotnet test in $SDK_IMAGE (repo: $HOST_ROOT)"
docker run --rm \
  -v "$HOST_ROOT:/src" -w /src \
  -v "$NUGET_VOLUME:/root/.nuget/packages" \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
  "$SDK_IMAGE" bash -c '
    set -uo pipefail
    failed=()
    for project in tests/*/*.csproj; do
      echo "==> $project"
      dotnet test "$project" --nologo -v quiet || failed+=("$project")
    done
    if [ ${#failed[@]} -gt 0 ]; then
      echo "FAILED: ${failed[*]}"
      exit 1
    fi
    echo "ALL TEST PROJECTS PASSED"
  '
