#!/bin/sh
# Builds and tests the solution inside the .NET SDK container, then checks formatting. This is the check to run before
# finishing any change (AGENTS.md, "Commands"): the result doesn't depend on the host, and binaries built in the
# container aren't subject to host policies such as Windows Smart App Control, which can block freshly built DLLs.
#
# Needs Docker. The repository is mounted read-only and copied without bin/obj, so host builds are left alone. The
# Docker socket is mounted so Testcontainers can start SQL Server next to the container.
#
# Usage, from any folder (Git Bash, WSL, macOS or Linux): scripts/test-in-container.sh
set -eu

image="mcr.microsoft.com/dotnet/sdk:11.0"

# Git Bash: keep /var/run/docker.sock and /src as they are, and give Docker a Windows path for the repository.
export MSYS_NO_PATHCONV=1
root=$(cd "$(dirname "$0")/.." && (pwd -W 2>/dev/null || pwd))

docker run --rm \
  -v "$root:/src:ro" \
  -v /var/run/docker.sock:/var/run/docker.sock \
  -e TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -e DOTNET_NOLOGO=1 \
  "$image" sh -ec '
    mkdir -p /work
    cd /src
    tar --exclude="./.git" --exclude="*/bin" --exclude="*/obj" -cf - . | tar -xf - -C /work
    cd /work
    dotnet build NativeOrchestrator.slnx
    dotnet test --solution NativeOrchestrator.slnx --no-build
    dotnet format whitespace NativeOrchestrator.slnx --verify-no-changes
  '
