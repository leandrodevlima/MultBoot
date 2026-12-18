#!/bin/bash
set -e
cd "$(dirname "$0")/../.."
mkdir -p out
dotnet "$(ls /usr/lib/dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1)" -nologo -target:exe -langversion:7.3 -nostdlib+ -out:out/recotest.exe -r:/usr/lib/mono/4.8-api/mscorlib.dll -r:/usr/lib/mono/4.8-api/System.dll -r:/usr/lib/mono/4.8-api/System.Core.dll src/Core/*.cs src/Core/Recovery/*.cs tools/recotest/Main.cs
