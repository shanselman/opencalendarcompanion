$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\install.ps1"
# The archive module uses New-Object during initialization, before our COM fake is safe.
Import-Module Microsoft.PowerShell.Archive -ErrorAction Stop

function Assert-True($Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

function Assert-Throws([scriptblock] $Action, [string] $MessagePattern) {
    $failure = $null
    try { & $Action } catch { $failure = $_ }
    Assert-True ($null -ne $failure) "Expected an error matching $MessagePattern"
    Assert-True ($failure.Exception.Message -match $MessagePattern) "Unexpected error: $failure"
}

function Test-ReleaseRequests {
    $calls = [Collections.Generic.List[object]]::new()
    $restFails = $false
    $hasGh = $true
    $ghExitCode = 0
    $ghOutput = @('{', '"tag_name": "v9.8.7",', '"assets": []', '}')

    function Invoke-RestMethod {
        [CmdletBinding()]
        param($Uri, $Headers)
        Assert-True ($Uri -eq 'https://api.github.com/repos/shanselman/opencalendarcompanion/releases/latest') 'Wrong release API URL'
        if ($restFails) { throw 'API rate limit exceeded (403)' }
        return [pscustomobject]@{ tag_name = 'v9.8.7'; assets = @() }
    }
    function Get-Command {
        param($Name, $CommandType, $ErrorAction)
        Assert-True ($Name -eq 'gh' -and $CommandType -eq 'Application') 'Expected GitHub CLI lookup'
        if ($hasGh) {
            return @(
                [pscustomobject]@{ Source = 'Invoke-TestGh' },
                [pscustomobject]@{ Source = 'Must-Not-Invoke-SecondGh' }
            )
        }
    }
    function Invoke-TestGh {
        $calls.Add(@($args))
        $global:LASTEXITCODE = $ghExitCode
        return $ghOutput
    }

    Assert-True ((Get-OpenCompanionRelease).tag_name -eq 'v9.8.7') 'REST release lookup failed'
    Assert-True ($calls.Count -eq 0) 'GitHub CLI was called despite REST success'

    $restFails = $true
    Assert-True ((Get-OpenCompanionRelease -WarningAction SilentlyContinue).tag_name -eq 'v9.8.7') 'GitHub CLI fallback did not parse multiline JSON'
    Assert-True (($calls[0] -join ' ') -eq 'api --hostname github.com --method GET repos/shanselman/opencalendarcompanion/releases/latest') 'Wrong GitHub CLI invocation'

    $hasGh = $false
    Assert-Throws { Get-OpenCompanionRelease } 'API rate limit exceeded.*Install GitHub CLI'
    Assert-True ($calls.Count -eq 1) 'Unavailable GitHub CLI was invoked'

    $hasGh = $true
    $ghExitCode = 1
    Assert-Throws { Get-OpenCompanionRelease -WarningAction SilentlyContinue } 'GitHub CLI could not fetch.*exit code 1'
    $ghExitCode = 0
    $ghOutput = 'invalid JSON'
    Assert-Throws { Get-OpenCompanionRelease -WarningAction SilentlyContinue } 'JSON'
}

Test-ReleaseRequests

$release = [pscustomobject]@{
    tag_name = 'v9.8.7'
    assets = @(
        [pscustomobject]@{ name = 'OpenCompanion-v9.8.7-win-x64.zip'; digest = "sha256:$('a' * 64)" },
        [pscustomobject]@{ name = 'OpenCompanion-v9.8.7-win-arm64.zip'; digest = "sha256:$('b' * 64)" }
    )
}
Assert-True ((Get-OpenCompanionAsset $release AMD64).name -like '*-win-x64.zip') 'Wrong x64 asset'
Assert-True ((Get-OpenCompanionAsset $release ARM64).name -like '*-win-arm64.zip') 'Wrong ARM64 asset'
Assert-Throws { Get-OpenCompanionAsset $release x86 } 'Unsupported Windows architecture'
$release.assets = @($release.assets[0])
Assert-Throws { Get-OpenCompanionAsset $release ARM64 } 'exactly one'
$release.assets[0].digest = $null
Assert-Throws { Get-OpenCompanionAsset $release AMD64 } 'no valid SHA-256'

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    Assert-Throws { Install-OpenCompanion } 'requires Windows'
    Write-Host 'Installer asset selection and unsupported-platform tests passed; Windows integration tests skipped.'
    return
}

$root = Join-Path ([IO.Path]::GetTempPath()) ("OpenCompanion-tests-" + [Guid]::NewGuid().ToString('N'))
$originalLocalAppData = $env:LOCALAPPDATA
$originalArchitecture = $env:PROCESSOR_ARCHITECTURE
$originalNativeArchitecture = $env:PROCESSOR_ARCHITEW6432

# Substitute only external boundaries; file extraction, hashing, and copying stay real.
function Invoke-RestMethod {
    [CmdletBinding()]
    param($Uri, $Headers)
    Assert-True ($Uri -eq 'https://api.github.com/repos/shanselman/opencalendarcompanion/releases/latest') 'Wrong release source'
    return $script:release
}
function Invoke-WebRequest {
    param($Uri, $Headers, [switch] $UseBasicParsing, $OutFile)
    Assert-True ($Uri -eq 'https://example.invalid/release.zip') 'Wrong asset URL'
    Copy-Item -LiteralPath $script:archive -Destination $OutFile
}
function Get-Process {
    [CmdletBinding()]
    param($Name)
    return $script:running
}
function New-Item {
    param($ItemType, $Path, [switch] $Force)
    if ($Path -eq [Environment]::GetFolderPath('Programs')) { return }
    Microsoft.PowerShell.Management\New-Item -ItemType $ItemType -Path $Path -Force:$Force
}
function New-Object {
    param($ComObject)
    Assert-True ($ComObject -eq 'WScript.Shell') 'Unexpected COM object'
    $shell = [pscustomobject]@{}
    $shell | Add-Member ScriptMethod CreateShortcut {
        param($Path)
        $shortcut = [pscustomobject]@{ Path = $Path; TargetPath = ''; WorkingDirectory = ''; IconLocation = '' }
        $shortcut | Add-Member ScriptMethod Save { $script:shortcuts.Add($this) }
        return $shortcut
    }
    return $shell
}
function Start-Process {
    param($FilePath, $WorkingDirectory)
    $script:launched = $FilePath
    Assert-True ($WorkingDirectory -eq (Split-Path $FilePath)) 'Wrong launch working directory'
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    $env:LOCALAPPDATA = Join-Path $root 'local'
    $env:PROCESSOR_ARCHITECTURE = 'x86'
    $env:PROCESSOR_ARCHITEW6432 = 'ARM64'
    $fixture = Join-Path $root 'fixture'
    New-Item -ItemType Directory -Path $fixture | Out-Null
    foreach ($name in 'OpenCalendarCompanion', 'OpenPeopleCompanion', 'OpenFilesCompanion') {
        Set-Content -LiteralPath (Join-Path $fixture "$name.exe") -Value 'new version'
    }
    $script:archive = Join-Path $root 'release.zip'
    Compress-Archive -Path "$fixture\*" -DestinationPath $script:archive
    $script:release = [pscustomobject]@{
        tag_name = 'v9.8.7'
        assets = @([pscustomobject]@{
            name = 'OpenCompanion-v9.8.7-win-arm64.zip'
            digest = "sha256:$((Get-FileHash $script:archive -Algorithm SHA256).Hash)"
            browser_download_url = 'https://example.invalid/release.zip'
        })
    }
    $script:running = @()
    $script:launched = $null
    $script:shortcuts = [Collections.Generic.List[object]]::new()
    $destination = Join-Path $env:LOCALAPPDATA 'Programs\OpenCompanion'

    Install-OpenCompanion
    Assert-True ($script:shortcuts.Count -eq 3) 'Expected a shortcut for each included companion'
    foreach ($shortcut in $script:shortcuts) {
        Assert-True (Test-Path -LiteralPath $shortcut.TargetPath -PathType Leaf) 'Shortcut target missing'
        Assert-True ($shortcut.WorkingDirectory -eq $destination) 'Wrong shortcut working directory'
    }
    $calendar = Join-Path $destination 'OpenCalendarCompanion.exe'
    Assert-True ($script:launched -eq $calendar) 'Calendar was not launched'

    Set-Content -LiteralPath $calendar -Value 'old version'
    $script:running = @([pscustomobject]@{ ProcessName = 'OpenCalendarCompanion' })
    Assert-Throws { Install-OpenCompanion } 'Close all running'
    Assert-True ((Get-Content $calendar) -eq 'old version') 'Running install was overwritten'
    $script:running = @()

    $correctDigest = $script:release.assets[0].digest
    $script:release.assets[0].digest = "sha256:$('0' * 64)"
    Assert-Throws { Install-OpenCompanion } 'failed SHA-256'
    Assert-True ((Get-Content $calendar) -eq 'old version') 'Checksum failure changed installed files'
    $script:release.assets[0].digest = $correctDigest

    $script:launched = $null
    Get-Content -LiteralPath "$PSScriptRoot\..\install.ps1" -Raw | Invoke-Expression
    Assert-True ((Get-Content $calendar) -eq 'new version') 'Reinstall did not replace old files'
    Assert-True ($script:launched -eq $calendar) 'Piped installer did not launch Calendar'

    Remove-Item -LiteralPath (Join-Path $fixture 'OpenPeopleCompanion.exe')
    Compress-Archive -Path "$fixture\*" -DestinationPath $script:archive -Force
    $script:release.assets[0].digest = "sha256:$((Get-FileHash $script:archive -Algorithm SHA256).Hash)"
    Set-Content -LiteralPath $calendar -Value 'keep me'
    Assert-Throws { Install-OpenCompanion } 'missing OpenPeopleCompanion.exe'
    Assert-True ((Get-Content $calendar) -eq 'keep me') 'Incomplete archive changed installed files'

    Write-Host 'All installer tests passed.'
}
finally {
    $env:LOCALAPPDATA = $originalLocalAppData
    $env:PROCESSOR_ARCHITECTURE = $originalArchitecture
    $env:PROCESSOR_ARCHITEW6432 = $originalNativeArchitecture
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
