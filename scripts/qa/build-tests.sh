#!/usr/bin/env bash
set -euo pipefail
OUT_DIR="${1:?Wymagany katalog wyjsciowy}"
/usr/bin/dotnet build SportRental.Client.Tests/SportRental.Client.Tests.csproj -c Release -o "$OUT_DIR/client" -m:4 -nodeReuse:false -p:UseSharedCompilation=false -nologo -v q
/usr/bin/dotnet build SportRental.Admin.Tests/SportRental.Admin.Tests.csproj -c Release -o "$OUT_DIR/admin" -m:4 -nodeReuse:false -p:UseSharedCompilation=false -nologo -v q
tar -cf - --exclude='bin' --exclude='obj' SportRentalHybrid.sln Directory.Build.props Directory.Packages.props SportRental.Client SportRental.Admin SportRental.Shared SportRental.Infrastructure | tar -xf - -C "$OUT_DIR"
