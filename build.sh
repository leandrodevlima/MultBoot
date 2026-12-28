#!/bin/bash
set -e
cd "$(dirname "$0")"
CSC=$(ls /usr/lib/dotnet/sdk/*/Roslyn/bincore/csc.dll | head -1)
REF=/usr/lib/mono/4.8-api
mkdir -p out
dotnet "$CSC" -nologo -target:winexe -platform:anycpu -optimize+ -langversion:7.3 -nostdlib+ -warnaserror- \
  -out:out/MultBoot.exe -win32manifest:src/App/app.manifest -win32icon:src/App/MultBoot.ico \
  -resource:src/App/MultBootWindow.ico,GravadorSD.MultBootWindow.ico \
  -r:$REF/mscorlib.dll -r:$REF/System.dll -r:$REF/System.Core.dll -r:$REF/System.Drawing.dll \
  -r:$REF/System.Windows.Forms.dll \
  src/Core/*.cs src/Core/Recovery/*.cs src/App/*.cs
ls -la out/MultBoot.exe
