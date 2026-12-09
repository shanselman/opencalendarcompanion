# Compatible with Windows PowerShell 5.1 and PowerShell 7.

function Get-OpenCompanionRelease {
    [CmdletBinding()]
    param()

    $endpoint = 'repos/shanselman/opencalendarcompanion/releases/latest'
    try {
        return Invoke-RestMethod -Uri "https://api.github.com/$endpoint" -Headers @{ 'User-Agent' = 'OpenCompanion-Installer' } -ErrorAction Stop
    }
    catch {
        $requestError = $_
        $gh = Get-Command gh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (!$gh) {
            throw "Could not fetch the latest release: $($requestError.Exception.Message) Install GitHub CLI and run 'gh auth login --hostname github.com', or download the release ZIP manually."
        }

        Write-Warning "Release API request failed: $($requestError.Exception.Message) Retrying with GitHub CLI."
        $json = & $gh.Source api --hostname github.com --method GET $endpoint
        if ($LASTEXITCODE -ne 0) {
            throw "GitHub CLI could not fetch the latest release (exit code $LASTEXITCODE). Check 'gh auth status --hostname github.com', or download the release ZIP manually."
        }
        return ($json -join "`n" | ConvertFrom-Json -ErrorAction Stop)
    }
}

function Get-OpenCompanionAsset {
    param(
        [Parameter(Mandatory = $true)] $Release,
        [Parameter(Mandatory = $true)] [string] $Architecture
    )

    $rid = switch ($Architecture) {
        'AMD64' { 'win-x64' }
        'ARM64' { 'win-arm64' }
        default { throw "Unsupported Windows architecture: $Architecture. OpenCompanion requires x64 or ARM64 Windows." }
    }
    $name = "OpenCompanion-$($Release.tag_name)-$rid.zip"
    $assets = @($Release.assets | Where-Object { $_.name -ceq $name })
    if ($assets.Count -ne 1) {
        throw "The latest release does not contain exactly one $name asset."
    }
    if ($assets[0].digest -notmatch '^sha256:[0-9a-fA-F]{64}$') {
        throw "The release asset has no valid SHA-256 digest. Nothing was installed."
    }
    return $assets[0]
}

function Install-OpenCompanion {
    [CmdletBinding()]
    param()

    $ErrorActionPreference = 'Stop'
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'OpenCompanion requires Windows.'
    }

    $apps = [ordered]@{
        OpenCalendarCompanion = 'Open Calendar Companion'
        OpenPeopleCompanion = 'Open People Companion'
        OpenFilesCompanion = 'Open Files Companion'
    }
    $installDirectory = Join-Path $env:LOCALAPPDATA 'Programs\OpenCompanion'
    $running = @(Get-Process -Name @($apps.Keys) -ErrorAction SilentlyContinue)
    if ($running.Count -gt 0) {
        throw 'Close all running OpenCompanion apps, then run this installer again. No files were changed.'
    }

    # A 32-bit or emulated shell can report its own architecture instead of Windows'.
    $architecture = $env:PROCESSOR_ARCHITEW6432
    if (!$architecture) { $architecture = $env:PROCESSOR_ARCHITECTURE }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $headers = @{ 'User-Agent' = 'OpenCompanion-Installer' }
    $release = Get-OpenCompanionRelease
    $asset = Get-OpenCompanionAsset -Release $release -Architecture $architecture
    $temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ("OpenCompanion-" + [Guid]::NewGuid().ToString('N'))

    try {
        New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null
        $zip = Join-Path $temporaryDirectory 'release.zip'
        Write-Host "Downloading $($asset.name)..."
        Invoke-WebRequest -Uri $asset.browser_download_url -Headers $headers -UseBasicParsing -OutFile $zip
        $expectedHash = $asset.digest.Substring('sha256:'.Length)
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ine $expectedHash) {
            throw 'The downloaded ZIP failed SHA-256 verification. Nothing was installed.'
        }

        $stagingDirectory = Join-Path $temporaryDirectory 'extracted'
        Expand-Archive -LiteralPath $zip -DestinationPath $stagingDirectory
        foreach ($required in 'OpenCalendarCompanion', 'OpenPeopleCompanion') {
            if (!(Test-Path -LiteralPath (Join-Path $stagingDirectory "$required.exe") -PathType Leaf)) {
                throw "The release ZIP is missing $required.exe. Nothing was installed."
            }
        }

        # Check again after downloading in case an app started while we waited.
        if (@(Get-Process -Name @($apps.Keys) -ErrorAction SilentlyContinue).Count -gt 0) {
            throw 'Close all running OpenCompanion apps, then run this installer again. No installed files were changed.'
        }
        New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
        $files = @($apps.Keys | ForEach-Object { "$_.exe" }) + @('README.md', 'LICENSE')
        foreach ($file in $files) {
            $source = Join-Path $stagingDirectory $file
            if (Test-Path -LiteralPath $source -PathType Leaf) {
                Copy-Item -LiteralPath $source -Destination $installDirectory -Force
            }
        }

        $startMenu = [Environment]::GetFolderPath('Programs')
        New-Item -ItemType Directory -Path $startMenu -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        foreach ($app in $apps.Keys) {
            $exe = Join-Path $installDirectory "$app.exe"
            if (Test-Path -LiteralPath $exe -PathType Leaf) {
                $shortcut = $shell.CreateShortcut((Join-Path $startMenu "$($apps[$app]).lnk"))
                $shortcut.TargetPath = $exe
                $shortcut.WorkingDirectory = $installDirectory
                $shortcut.IconLocation = "$exe,0"
                $shortcut.Save()
            }
        }

        Start-Process -FilePath (Join-Path $installDirectory 'OpenCalendarCompanion.exe') -WorkingDirectory $installDirectory
        Write-Host "Installed $($release.tag_name) to $installDirectory and launched Calendar."
        Write-Host 'Open the other companions from Start. To pin an app, right-click its running taskbar button and choose Pin to taskbar.'
    }
    finally {
        if (Test-Path -LiteralPath $temporaryDirectory) {
            Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Install-OpenCompanion
}
