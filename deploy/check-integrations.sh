#!/usr/bin/env bash
# Linux CI only. Use a clean checkout with persist-credentials disabled.
set -euo pipefail
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
sdk=mcr.microsoft.com/dotnet/sdk:10.0
mkdir "$scratch/packages" "$scratch/build"
git archive HEAD -- Directory.Build.props global.json 'src/**/*.cs' 'src/**/*.csproj' \
  integrations/ManInBlack tools/bench | tar -x -C "$scratch/build"
common=(--rm --user "$(id -u):$(id -g)" --cap-drop ALL --security-opt no-new-privileges
        -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
        -e NUGET_PACKAGES=/packages)
docker run "${common[@]}" -v "$scratch/packages:/packages" -v "$scratch/build:/build" \
  -w /build "$sdk" bash -ec '
    config=integrations/ManInBlack/NuGet.Config
    dotnet restore integrations/ManInBlack --configfile "$config"
    dotnet restore tools/bench --configfile "$config"
    dotnet build tools/bench --no-restore -c Release
  '
# SQLite loads its native library from the temporary build output.
docker run "${common[@]}" --pull=never --network none --read-only --tmpfs /tmp:rw,exec,nosuid,nodev,mode=1777 \
  -v "$scratch/packages:/packages:ro" -v "$PWD:/checkout:ro" -w /checkout "$sdk" \
  pwsh -NoProfile -File integrations/ManInBlack/Loopback.ps1 -Revision HEAD
