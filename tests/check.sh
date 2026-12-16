#!/bin/bash
# Offline tests use fake Steam services, temporary saves and synthetic frame timings.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ -x build/tools/dotnet/dotnet ]]; then
	export DOTNET_ROOT="$PWD/build/tools/dotnet" PATH="$PWD/build/tools/dotnet:$PATH"
	export DOTNET_CLI_HOME="$PWD/build/tools/dotnet-home" NUGET_PACKAGES="$PWD/build/tools/nuget"
fi
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
for suite in SteamCm Progress Perf; do
	dotnet run --project "tests/$suite" --artifacts-path "$PWD/build/tests" -c Release
done
python3 -B -m unittest discover -s tests -p 'test_*.py'
