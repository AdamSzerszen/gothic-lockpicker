# Fails when a package the app uses (directly or not) is missing from THIRD-PARTY-NOTICES.md.
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
dotnet restore "$root/src/GothicLockpicker.App" | Out-Null
$json = dotnet list "$root/src/GothicLockpicker.App" package --include-transitive --format json | Out-String
if ($LASTEXITCODE -ne 0) { throw "dotnet list failed: $json" }
$frameworks = ($json | ConvertFrom-Json).projects.frameworks
$packages = @($frameworks.topLevelPackages.id) + @($frameworks.transitivePackages.id) | Where-Object { $_ } | Sort-Object -Unique
if ($packages.Count -lt 10) { throw "Unexpectedly few packages: $packages" }
$notices = Get-Content "$root/THIRD-PARTY-NOTICES.md" -Raw
$patterns = [regex]::Matches($notices, '`([^`]+)`') | ForEach-Object { $_.Groups[1].Value }
$missing = $packages | Where-Object { $id = $_; -not ($patterns | Where-Object { $id -like $_ }) }
$noText = $patterns | Where-Object { $_ -like "*.txt" -and $_ -notlike "dotnet-runtime*" -and -not (Test-Path "$root/licenses/$_") }
if ($missing) { throw "Not listed in THIRD-PARTY-NOTICES.md: $($missing -join ', ')" }
if ($noText) { throw "Missing in licenses/: $($noText -join ', ')" }
"All $($packages.Count) packages are listed."
