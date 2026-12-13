# SPDX-License-Identifier: MIT
<#
.SYNOPSIS
  Zero-dependency portable build script for Second Screen.
  Uses Windows's built-in .NET Framework 4.8 C# compiler (csc.exe) - no Visual Studio or SDK required.
  Places the standalone binary in bin\SecondScreen.exe and optionally builds the Portable ZIP,
  Windows Setup Installer, and SHA256SUMS.txt under dist\.
#>
param(
    [switch]$SkipZip,
    [switch]$BuildInstaller,
    [string]$ReleaseTag = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc  = Join-Path $env:SystemRoot "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $Csc)) {
    throw "Built-in .NET Framework 64-bit csc.exe not found at $Csc"
}

$asmInfoPath = Join-Path $Root "src\AssemblyInfo.cs"
$asmVer = "1.0.0"
if (Test-Path $asmInfoPath) {
    $mVer = [regex]::Match((Get-Content $asmInfoPath -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)')
    if ($mVer.Success) { $asmVer = $mVer.Groups[1].Value }
}

if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) {
    $tagVer = $ReleaseTag.TrimStart('v')
    if ($tagVer -ne $asmVer) {
        throw "ReleaseTag '$ReleaseTag' does not match src\AssemblyInfo.cs AssemblyInformationalVersion ('$asmVer')."
    }
}

$verNum = if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) { $ReleaseTag.TrimStart('v') } else { $asmVer }
$baseSemVer = ($verNum -split '-', 2)[0]
$numericVer = "$baseSemVer.0"

$BinDir = Join-Path $Root "bin"
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
$OutExe = Join-Path $BinDir "SecondScreen.exe"

$DistDir = Join-Path $Root "dist"
$StageDir = Join-Path $DistDir "stage"
$ZipPath = Join-Path $DistDir "SecondScreen-Portable-win64.zip"

# Ensure crisp high-DPI icons exist
$IcoPath = Join-Path $Root "ui\secondscreen.ico"
if (-not (Test-Path $IcoPath)) {
    Write-Host "[Second Screen] Generating icons..."
    python -B (Join-Path $Root "ui\generate_icons.py")
    if ($LASTEXITCODE -ne 0) {
        throw "Icon generation failed with exit code $LASTEXITCODE"
    }
}

$Sources = @(Get-ChildItem -Path (Join-Path $Root "src") -Filter "*.cs" | ForEach-Object { $_.FullName })
[Array]::Sort($Sources, [StringComparer]::Ordinal)

$ArgsList = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/highentropyva+",
    "/optimize+",
    "/unsafe",
    "/warn:4",
    "/warnaserror+",
    "/out:$OutExe",
    "/win32icon:$IcoPath",
    "/reference:System.dll",
    "/reference:System.Core.dll",
    "/reference:System.Drawing.dll",
    "/reference:System.Windows.Forms.dll",
    "/resource:$(Join-Path $Root 'ui\host.html'),host.html",
    "/resource:$(Join-Path $Root 'ui\client.html'),client.html",
    "/resource:$(Join-Path $Root 'ui\manifest.json'),manifest.json",
    "/resource:$(Join-Path $Root 'ui\icon-192.png'),icon-192.png",
    "/resource:$(Join-Path $Root 'ui\icon-512.png'),icon-512.png",
    "/resource:$IcoPath,secondscreen.ico"
) + $Sources

Write-Host "[Second Screen] Compiling $($Sources.Count) C# modules with csc.exe (/warn:4 /warnaserror+)..."
& $Csc @ArgsList
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe compilation failed with exit code $LASTEXITCODE"
}

# Deterministic PE/CLR normalization (fixed-point build across repeated .NET 4.8 csc.exe passes):
# Legacy .NET 4.8 csc.exe embeds wall-clock PE TimeDateStamp and a random CLR MVID GUID (in #GUID and
# <PrivateImplementationDetails>{MVID} in #Strings). Derive both deterministically from SHA-256 of inputs.
function Normalize-DeterministicPe([string]$ExePath, [string[]]$InputFiles) {
    $sortedInputs = [string[]]$InputFiles.Clone()
    [Array]::Sort($sortedInputs, [StringComparer]::Ordinal)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $ms = New-Object System.IO.MemoryStream
        try {
            foreach ($f in $sortedInputs) {
                $nameBytes = [System.Text.Encoding]::UTF8.GetBytes((Split-Path -Leaf $f) + "`n")
                $ms.Write($nameBytes, 0, $nameBytes.Length)
                $fb = [System.IO.File]::ReadAllBytes($f)
                $ms.Write($fb, 0, $fb.Length)
            }
            $digest = $sha.ComputeHash($ms.ToArray())
        } finally {
            $ms.Dispose()
        }
    } finally {
        $sha.Dispose()
    }

    $bytes = [System.IO.File]::ReadAllBytes($ExePath)
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($bytes[$pe] -ne 0x50 -or $bytes[$pe + 1] -ne 0x45) {
        throw "Invalid PE signature in $ExePath"
    }

    # 1. Deterministic COFF TimeDateStamp (derived from input digest, top bit cleared)
    $ts = [BitConverter]::ToUInt32($digest, 16) -band 0x7FFFFFFF
    $tsBytes = [BitConverter]::GetBytes([uint32]$ts)
    [Array]::Copy($tsBytes, 0, $bytes, $pe + 8, 4)

    $numSect = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $optSize = [BitConverter]::ToUInt16($bytes, $pe + 20)
    $optOff  = $pe + 24
    $magic   = [BitConverter]::ToUInt16($bytes, $optOff)
    $ddOff   = $optOff + $(if ($magic -eq 0x20B) { 112 } else { 96 })
    $sectOff = $optOff + $optSize

    $rvaToOff = {
        param([uint32]$rva)
        for ($i = 0; $i -lt $numSect; $i++) {
            $s = $sectOff + ($i * 40)
            $vsz = [BitConverter]::ToUInt32($bytes, $s + 8)
            $va  = [BitConverter]::ToUInt32($bytes, $s + 12)
            $rsz = [BitConverter]::ToUInt32($bytes, $s + 16)
            $ra  = [BitConverter]::ToUInt32($bytes, $s + 20)
            $span = [Math]::Max($vsz, $rsz)
            if ($rva -ge $va -and $rva -lt ($va + $span)) {
                return [int]($ra + ($rva - $va))
            }
        }
        return -1
    }

    # 2. Locate CLR Metadata (#GUID MVID and #Strings <PrivateImplementationDetails>{MVID})
    $clrRva = [BitConverter]::ToUInt32($bytes, $ddOff + (14 * 8))
    if ($clrRva -gt 0) {
        $clrOff = & $rvaToOff $clrRva
        $metaRva = [BitConverter]::ToUInt32($bytes, $clrOff + 8)
        $metaOff = & $rvaToOff $metaRva
        if ($metaOff -gt 0 -and $bytes[$metaOff] -eq 0x42 -and $bytes[$metaOff + 1] -eq 0x53 -and $bytes[$metaOff + 2] -eq 0x4A -and $bytes[$metaOff + 3] -eq 0x42) {
            $verLen = [BitConverter]::ToInt32($bytes, $metaOff + 12)
            $hdrPos = $metaOff + 16 + $verLen
            $nStreams = [BitConverter]::ToUInt16($bytes, $hdrPos + 2)
            $pos = $hdrPos + 4
            $guidOff = -1; $guidSz = 0
            $strOff  = -1; $strSz  = 0
            for ($k = 0; $k -lt $nStreams; $k++) {
                $sOff = [BitConverter]::ToInt32($bytes, $pos)
                $sSz  = [BitConverter]::ToInt32($bytes, $pos + 4)
                $nameStart = $pos + 8
                $nameEnd = $nameStart
                while ($bytes[$nameEnd] -ne 0) { $nameEnd++ }
                $sName = [System.Text.Encoding]::ASCII.GetString($bytes, $nameStart, $nameEnd - $nameStart)
                $pos = $nameEnd + 1
                while (($pos % 4) -ne 0) { $pos++ }
                if ($sName -eq "#GUID")    { $guidOff = $metaOff + $sOff; $guidSz = $sSz }
                if ($sName -eq "#Strings") { $strOff  = $metaOff + $sOff; $strSz  = $sSz }
            }
            if ($guidOff -gt 0 -and $guidSz -ge 16) {
                $oldMvidBytes = New-Object byte[] 16
                [Array]::Copy($bytes, $guidOff, $oldMvidBytes, 0, 16)
                $oldGuid = New-Object System.Guid (,$oldMvidBytes)
                $oldAscii = [System.Text.Encoding]::ASCII.GetBytes($oldGuid.ToString("D").ToUpperInvariant())

                $newMvidBytes = New-Object byte[] 16
                [Array]::Copy($digest, 0, $newMvidBytes, 0, 16)
                $newMvidBytes[7] = [byte](($newMvidBytes[7] -band 0x0F) -bor 0x40)
                $newMvidBytes[8] = [byte](($newMvidBytes[8] -band 0x3F) -bor 0x80)
                $newGuid = New-Object System.Guid (,$newMvidBytes)
                $newAscii = [System.Text.Encoding]::ASCII.GetBytes($newGuid.ToString("D").ToUpperInvariant())

                [Array]::Copy($newMvidBytes, 0, $bytes, $guidOff, 16)

                if ($strOff -gt 0 -and $strSz -ge 36) {
                    $limit = $strOff + $strSz - 36
                    for ($idx = $strOff; $idx -le $limit; $idx++) {
                        if ($bytes[$idx] -eq $oldAscii[0] -and $bytes[$idx + 8] -eq $oldAscii[8]) {
                            $match = $true
                            for ($j = 1; $j -lt 36; $j++) {
                                if ($bytes[$idx + $j] -ne $oldAscii[$j]) { $match = $false; break }
                            }
                            if ($match) {
                                [Array]::Copy($newAscii, 0, $bytes, $idx, 36)
                                $idx += 35
                            }
                        }
                    }
                }
            }
        }
    }

    [System.IO.File]::WriteAllBytes($ExePath, $bytes)
}

$InputAssets = @(
    (Join-Path $Root "ui\host.html"),
    (Join-Path $Root "ui\client.html"),
    (Join-Path $Root "ui\manifest.json"),
    (Join-Path $Root "ui\icon-192.png"),
    (Join-Path $Root "ui\icon-512.png"),
    $IcoPath
) + $Sources
Normalize-DeterministicPe $OutExe $InputAssets

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$exeHash = (Get-FileHash $OutExe -Algorithm SHA256).Hash.ToLower()
[System.IO.File]::WriteAllText((Join-Path $BinDir "SecondScreen.exe.sha256"), "$exeHash  SecondScreen.exe`n", $utf8NoBom)

$exeSize = (Get-Item $OutExe).Length
Write-Host ("[Second Screen] Built deterministic bin\SecondScreen.exe: {0:N0} bytes ({1:N2} KB) SHA-256: {2}" -f $exeSize, ($exeSize / 1KB), $exeHash)

# Create Smart-App-Control-safe Windows shortcut "Start Second Screen.lnk" at root with crisp high-DPI icon
try {
    $Wsh = New-Object -ComObject WScript.Shell
    $LnkPath = Join-Path $Root "Start Second Screen.lnk"
    $Sc = $Wsh.CreateShortcut($LnkPath)
    $Sc.TargetPath = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $Sc.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$(Join-Path $Root 'Launch-SecondScreen.ps1')`""
    $Sc.WorkingDirectory = $Root
    $Sc.IconLocation = "$IcoPath,0"
    $Sc.WindowStyle = 7
    $Sc.Description = "Launch Second Screen - Universal Multi-Display Engine (Smart App Control Safe)"
    $Sc.Save()
    Write-Host "[Second Screen] Created Smart-App-Control-safe shortcut: Start Second Screen.lnk"
} catch {
    Write-Warning "Could not create shortcut: $($_.Exception.Message)"
}

$sumEntries = @()

if (-not $SkipZip) {
    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
    if (Test-Path $StageDir) { Remove-Item $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $StageDir | Out-Null

    # Place SecondScreen.exe right at the portable root alongside Start-SecondScreen.cmd & driver/
    Copy-Item $OutExe (Join-Path $StageDir "SecondScreen.exe") -Force
    Copy-Item (Join-Path $Root "Start-SecondScreen.cmd") (Join-Path $StageDir "Start-SecondScreen.cmd") -Force
    Copy-Item (Join-Path $Root "Launch-SecondScreen.ps1") (Join-Path $StageDir "Launch-SecondScreen.ps1") -Force
    Copy-Item (Join-Path $Root "src") (Join-Path $StageDir "src") -Recurse -Force
    New-Item -ItemType Directory -Force -Path (Join-Path $StageDir "ui") | Out-Null
    foreach ($u in @("host.html","client.html","manifest.json","icon-192.png","icon-512.png","secondscreen.ico")) {
        Copy-Item (Join-Path $Root "ui\$u") (Join-Path $StageDir "ui\$u") -Force
    }
    Copy-Item (Join-Path $Root "driver") (Join-Path $StageDir "driver") -Recurse -Force
    foreach ($doc in @("LICENSE","NOTICE","SECURITY.md","USER_GUIDE.md")) {
        $dp = Join-Path $Root $doc
        if (Test-Path $dp) { Copy-Item $dp (Join-Path $StageDir $doc) -Force }
    }

    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
    Compress-Archive -Path (Join-Path $StageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal
    Remove-Item $StageDir -Recurse -Force

    $zipSize = (Get-Item $ZipPath).Length
    Write-Host ("[Second Screen] Portable ZIP: {0:N0} bytes ({1:N2} MB) - Target: < 10.00 MB" -f $zipSize, ($zipSize / 1MB))
    if ($zipSize -ge 10MB) {
        throw "Portable ZIP exceeded 10 MB ceiling!"
    }

    $zipHash = (Get-FileHash $ZipPath -Algorithm SHA256).Hash.ToLower()
    if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) {
        $versionedZipName = "SecondScreen-$ReleaseTag-win64-portable.zip"
        $versionedZipPath = Join-Path $DistDir $versionedZipName
        Copy-Item $ZipPath $versionedZipPath -Force
        $sumEntries += "$zipHash  $versionedZipName"
    } else {
        $sumEntries += "$zipHash  SecondScreen-Portable-win64.zip"
    }
}

if ($BuildInstaller) {
    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
    $iscc = @(
        (Get-Command "iscc" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

    if (-not $iscc) {
        throw "Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 6 to build the Windows installer."
    }

    $setupBase = if (-not [string]::IsNullOrWhiteSpace($ReleaseTag)) { "SecondScreen-$ReleaseTag-win64-setup" } else { "SecondScreen-v$verNum-win64-setup" }
    $issPath = Join-Path $Root "packaging\SecondScreen.iss"
    Write-Host "[Second Screen] Building Windows Installer ($setupBase.exe) with Inno Setup..."
    & $iscc "/Q" "/DMyAppVersion=$verNum" "/DMyAppNumericVersion=$numericVer" "/DMyOutputBaseFilename=$setupBase" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE"
    }
    $setupPath = Join-Path $DistDir "$setupBase.exe"
    $setupSize = (Get-Item $setupPath).Length
    $setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash.ToLower()
    Write-Host ("[Second Screen] Windows Installer: {0:N0} bytes ({1:N2} MB)" -f $setupSize, ($setupSize / 1MB))
    $sumEntries += "$setupHash  $setupBase.exe"
}

if ($sumEntries.Count -gt 0) {
    [System.IO.File]::WriteAllText((Join-Path $DistDir "SHA256SUMS.txt"), (($sumEntries -join "`n") + "`n"), $utf8NoBom)
}
