@echo off
setlocal DisableDelayedExpansion
set "CDIR_INSTALL_DIR=E:\CDir"
set "CDIR_UPDATE_SCRIPT=%~f0"

powershell.exe -NoLogo -NoProfile -NonInteractive -Command "$body = ([IO.File]::ReadAllText($env:CDIR_UPDATE_SCRIPT) -split '(?m)^:CDIR_POWERSHELL\r?$', 2)[1]; & ([scriptblock]::Create($body))"

set "CDIR_UPDATE_EXIT_CODE=%errorlevel%"
pause
exit /b %CDIR_UPDATE_EXIT_CODE%

:CDIR_POWERSHELL
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Format-DownloadSize([double]$Bytes) {
    if ($Bytes -ge 1GB) { return '{0:N1} GiB' -f ($Bytes / 1GB) }
    if ($Bytes -ge 1MB) { return '{0:N1} MiB' -f ($Bytes / 1MB) }
    if ($Bytes -ge 1KB) { return '{0:N1} KiB' -f ($Bytes / 1KB) }
    return '{0:N0} B' -f $Bytes
}

function Save-ReleaseDownload([string]$Uri, [string]$Destination, [string]$Tag, [string]$Name) {
    $request = [Net.WebRequest]::Create($Uri)
    $request.Timeout = 30000
    $request.ReadWriteTimeout = 30000
    $response = $request.GetResponse()
    $inputStream = $null
    $outputStream = $null
    $previousWidth = 0
    try {
        $totalBytes = $response.ContentLength
        if ($totalBytes -le 0) {
            # Some proxies remove Content-Length. GitHub also publishes the ZIP size.
            try {
                $metadata = Invoke-RestMethod -TimeoutSec 15 -Uri ('https://api.github.com/repos/whwuhan/CDir/releases/tags/' + $Tag)
                $asset = $metadata.assets | Where-Object { $_.name -ceq $Name } | Select-Object -First 1
                $totalBytes = [long]$asset.size
            } catch {
                $totalBytes = -1
            }
        }
        $totalSize = if ($totalBytes -gt 0) { Format-DownloadSize $totalBytes } else { 'unknown size' }
        $inputStream = $response.GetResponseStream()
        $outputStream = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew)
        $buffer = [byte[]]::new(128KB)
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $received = [long]0
        $lastBytes = [long]0
        $lastSeconds = 0.0
        do {
            $read = $inputStream.Read($buffer, 0, $buffer.Length)
            if ($read -gt 0) {
                $outputStream.Write($buffer, 0, $read)
                $received += $read
            }
            $seconds = $clock.Elapsed.TotalSeconds
            if ($read -eq 0 -and $totalBytes -gt 0 -and $received -ne $totalBytes) {
                throw "Download size mismatch. Expected $totalBytes bytes and received $received."
            }
            if ($read -eq 0 -or $seconds - $lastSeconds -ge 0.5) {
                $speed = if ($read -eq 0) { $received / [Math]::Max($seconds, 0.001) }
                    else { ($received - $lastBytes) / ($seconds - $lastSeconds) }
                $percent = if ($totalBytes -gt 0) {
                    '{0:N1}%' -f [Math]::Min(100, 100.0 * $received / $totalBytes)
                } else { 'percentage unavailable' }
                $line = 'Downloaded {0} / {1}  ({2})  {3}/s' -f (Format-DownloadSize $received), $totalSize, $percent, (Format-DownloadSize $speed)
                Write-Host -NoNewline ("`r" + $line.PadRight($previousWidth))
                $previousWidth = $line.Length
                $lastBytes = $received
                $lastSeconds = $seconds
            }
        } while ($read -gt 0)
    } finally {
        if ($previousWidth -gt 0) { Write-Host }
        if ($outputStream) { $outputStream.Dispose() }
        if ($inputStream) { $inputStream.Dispose() }
        $response.Dispose()
    }
}

$repo = 'https://github.com/whwuhan/CDir'
$release = Invoke-WebRequest -UseBasicParsing -Uri ($repo + '/releases/latest')
$tagPath = $release.BaseResponse.ResponseUri.AbsolutePath
if ($tagPath -notmatch '^/whwuhan/CDir/releases/tag/(v?[0-9]+\.[0-9]+\.[0-9]+)$') {
    throw ('Unexpected release URL: ' + $tagPath)
}
$tag = $Matches[1]
$name = 'CDir_WinX64_v' + $tag.TrimStart('v') + '.zip'
$downloads = Join-Path $env:USERPROFILE 'Downloads'
[void][IO.Directory]::CreateDirectory($downloads)
$zip = Join-Path $downloads $name
$tempZip = $zip + '.' + [Guid]::NewGuid().ToString('N') + '.part'
Write-Host ('Downloading ' + $name + ' ...')
try {
    Save-ReleaseDownload ($repo + '/releases/download/' + $tag + '/' + $name) $tempZip $tag $name
    Move-Item -LiteralPath $tempZip -Destination $zip -Force
} finally {
    if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force }
}

$installDir = [IO.Path]::GetFullPath($env:CDIR_INSTALL_DIR)
$installedExe = Join-Path $installDir 'CDir.exe'
$reopen = $false
if (Test-Path -LiteralPath $installedExe -PathType Leaf) {
    foreach ($process in (Get-Process -Name CDir -ErrorAction SilentlyContinue)) {
        $processPath = $process.Path
        if ($process.HasExited) { continue }
        if (-not $processPath) { throw ('Could not verify the path of CDir process ' + $process.Id + '.') }
        if (-not [string]::Equals([IO.Path]::GetFullPath($processPath), $installedExe, [StringComparison]::OrdinalIgnoreCase)) { continue }
        Write-Host ('Closing CDir process ' + $process.Id + ' ...')
        try {
            if ($process.CloseMainWindow()) {
                $reopen = $true
                if ($process.WaitForExit(10000)) { continue }
            }
            if (-not $process.HasExited) {
                $process.Kill()
                $reopen = $true
            }
            if (-not $process.WaitForExit(5000)) { throw ('CDir process ' + $process.Id + ' did not exit.') }
        } catch {
            if (-not $process.HasExited) { throw }
        }
    }
}

$recoveryExe = Join-Path $installDir 'CDirRecovery.exe'
foreach ($monitor in (Get-Process -Name CDirRecovery -ErrorAction SilentlyContinue)) {
    if ($monitor.Path -eq $recoveryExe -and !$monitor.WaitForExit(15000)) {
        throw 'The workspace recovery helper did not exit.'
    }
}
[void][IO.Directory]::CreateDirectory($installDir)
& (Join-Path $env:SystemRoot 'System32\tar.exe') -xf $zip -C $installDir --strip-components 1
if ($LASTEXITCODE -ne 0) { throw ('ZIP extraction failed with exit code ' + $LASTEXITCODE) }
if (-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) { throw 'The ZIP did not install CDir.exe.' }
try { Remove-Item -LiteralPath $zip }
catch { Write-Warning ('Could not remove the downloaded ZIP. ' + $_.Exception.Message) }
if ($reopen) {
    Start-Process -FilePath $installedExe -WorkingDirectory $installDir
    Write-Host ('Update complete. Reopened CDir from ' + $installDir)
} else {
    Write-Host ('Update complete. CDir is installed in ' + $installDir)
}
