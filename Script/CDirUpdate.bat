@echo off
setlocal DisableDelayedExpansion
set "CDIR_INSTALL_DIR=E:\CDir"

powershell.exe -NoLogo -NoProfile -NonInteractive -Command ^
    "$ErrorActionPreference = 'Stop';" ^
    "$ProgressPreference = 'SilentlyContinue';" ^
    "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12;" ^
    "$repo = 'https://github.com/whwuhan/CDir';" ^
    "$release = Invoke-WebRequest -UseBasicParsing -Uri ($repo + '/releases/latest');" ^
    "$tagPath = $release.BaseResponse.ResponseUri.AbsolutePath;" ^
    "if ($tagPath -notmatch '^/whwuhan/CDir/releases/tag/(v?[0-9]+\.[0-9]+\.[0-9]+)$') { throw ('Unexpected release URL: ' + $tagPath) };" ^
    "$tag = $Matches[1];" ^
    "$name = 'CDir_WinX64_v' + $tag.TrimStart('v') + '.zip';" ^
    "$downloads = Join-Path $env:USERPROFILE 'Downloads';" ^
    "[void][IO.Directory]::CreateDirectory($downloads);" ^
    "$zip = Join-Path $downloads $name;" ^
    "$tempZip = $zip + '.' + [Guid]::NewGuid().ToString('N') + '.part';" ^
    "Write-Host ('Downloading ' + $name + ' ...');" ^
    "try {" ^
    "    Invoke-WebRequest -UseBasicParsing -Uri ($repo + '/releases/download/' + $tag + '/' + $name) -OutFile $tempZip;" ^
    "    Move-Item -LiteralPath $tempZip -Destination $zip -Force;" ^
    "} finally {" ^
    "    if (Test-Path -LiteralPath $tempZip) { Remove-Item -LiteralPath $tempZip -Force };" ^
    "};" ^
    "$installDir = [IO.Path]::GetFullPath($env:CDIR_INSTALL_DIR);" ^
    "$installedExe = Join-Path $installDir 'CDir.exe';" ^
    "if (Test-Path -LiteralPath $installedExe -PathType Leaf) {" ^
    "    foreach ($process in (Get-Process -Name CDir -ErrorAction SilentlyContinue)) {" ^
    "        $processPath = $process.Path;" ^
    "        if ($process.HasExited) { continue };" ^
    "        if (-not $processPath) { throw ('Could not verify the path of CDir process ' + $process.Id + '.') };" ^
    "        if (-not [string]::Equals([IO.Path]::GetFullPath($processPath), $installedExe, [StringComparison]::OrdinalIgnoreCase)) { continue };" ^
    "        Write-Host ('Closing CDir process ' + $process.Id + ' ...');" ^
    "        try {" ^
    "            if ($process.CloseMainWindow() -and $process.WaitForExit(10000)) { continue };" ^
    "            if (-not $process.HasExited) { $process.Kill() };" ^
    "            if (-not $process.WaitForExit(5000)) { throw ('CDir process ' + $process.Id + ' did not exit.') };" ^
    "        } catch {" ^
    "            if (-not $process.HasExited) { throw };" ^
    "        };" ^
    "    };" ^
    "};" ^
    "[void][IO.Directory]::CreateDirectory($installDir);" ^
    "& (Join-Path $env:SystemRoot 'System32\tar.exe') -xf $zip -C $installDir --strip-components 1;" ^
    "if ($LASTEXITCODE -ne 0) { throw ('ZIP extraction failed with exit code ' + $LASTEXITCODE) };" ^
    "Write-Host ('Extracted to ' + $installDir);" ^
    "Remove-Item -LiteralPath $zip;"

set "CDIR_UPDATE_EXIT_CODE=%errorlevel%"
pause
exit /b %CDIR_UPDATE_EXIT_CODE%
