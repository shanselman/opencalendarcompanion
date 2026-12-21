#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Push-Location (Join-Path $PSScriptRoot '..')
try {
    if (-not $IsWindows) { throw 'Verification requires Windows (WinForms and native window tests).' }
    $revision = git rev-parse HEAD
    if (git status --porcelain) { $revision += ' + working tree changes' }
    Write-Host "Verifying $revision"

    dotnet build OpenCalendarCompanion.slnx -c Release
    dotnet test OpenCalendarCompanion.slnx -c Release --no-build
    dotnet build tests\CalendarDesktop.cs -c Release
    $suites = Get-ChildItem -File tests\*.test.js, tests\*.test.cjs
    if (-not $suites) { throw 'No companion UI tests found.' }
    node --test $suites.FullName

    Write-Host 'Automated checks passed. Native desktop interactions are separate; see .github\skills\verify\SKILL.md.'
} finally {
    Pop-Location
}
