#!/usr/bin/env bash
set -euo pipefail
OUT_DIR="${1:?Wymagany katalog wyjsciowy}"
/usr/bin/dotnet build SportRental.Client.Tests/SportRental.Client.Tests.csproj -c Release -o "$OUT_DIR/client" -m:4 -nodeReuse:false -p:UseSharedCompilation=false -nologo -v q
/usr/bin/dotnet build SportRental.Admin.Tests/SportRental.Admin.Tests.csproj -c Release -o "$OUT_DIR/admin" -m:4 -nodeReuse:false -p:UseSharedCompilation=false -nologo -v q
tar -cf - \
  --exclude='bin' --exclude='obj' --exclude='node_modules' \
  --exclude='playwright-report' --exclude='test-results' --exclude='*.nupkg' \
  SportRentalHybrid.sln Directory.Build.props Directory.Packages.props nuget.config .gitignore \
  README.md CASE_STUDY.md SECURITY.md CHANGELOG.md CONTRIBUTING.md CODE_OF_CONDUCT.md \
  LICENSE COMMERCIAL_LICENSE.md AGENTS.md CLAUDE.md kombajn.toml appsettings.Development.json.example \
  SportRental.Client SportRental.Admin SportRental.Shared SportRental.Infrastructure \
  SportRental.Client.Tests SportRental.Admin.Tests SportRental.DbTool \
  doc docs scripts tests/e2e nuget ziarno-packages .github .windsurf | tar -xf - -C "$OUT_DIR"
