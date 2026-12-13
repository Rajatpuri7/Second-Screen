# SPDX-License-Identifier: MIT
<#
.SYNOPSIS
  Zero-dependency, Windows 11 Smart-App-Control-safe launcher for Second Screen.
  Compiles the open-source C# 5.0 engine modules in memory via Windows's built-in Microsoft-signed .NET 4.8 runtime
  (zero unsigned .exe loaded from disk, zero external dependencies, 100% transparent & auditable).
#>
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ForwardArgs
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$LogPath = Join-Path $env:TEMP "SecondScreen.log"
$IsHeadless = $false
if ($ForwardArgs) {
    foreach ($a in $ForwardArgs) {
        if ($a -eq "--headless" -or $a -eq "--self-test" -or $a -eq "--bench-codecs") { $IsHeadless = $true }
    }
}

function Show-ErrorBox([string]$Title, [string]$Msg) {
    try {
        [System.IO.File]::AppendAllText($LogPath, "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') [LAUNCHER] $Title : $Msg`r`n", [System.Text.Encoding]::UTF8)
    } catch {}
    if ($IsHeadless) {
        [Console]::Error.WriteLine("$Title : $Msg")
    } else {
        try {
            Add-Type -AssemblyName System.Windows.Forms
            [System.Windows.Forms.MessageBox]::Show(
                "$Msg`r`n`r`nDiagnostic log: $LogPath",
                $Title,
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Error
            ) | Out-Null
        } catch {
            Write-Error "$Title : $Msg"
        }
    }
}

try {
    $SrcDir = Join-Path $Root "src"
    if (-not (Test-Path $SrcDir)) {
        throw "Source directory not found: $SrcDir"
    }

    $Sources = [string[]](Get-ChildItem -Path $SrcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object {
        [System.IO.File]::ReadAllText($_.FullName, [System.Text.Encoding]::UTF8)
    })

    $cp = New-Object System.CodeDom.Compiler.CompilerParameters
    $cp.GenerateInMemory = $true
    $cp.GenerateExecutable = $false
    $cp.CompilerOptions = "/unsafe /optimize+"
    $cp.ReferencedAssemblies.Add("System.dll") | Out-Null
    $cp.ReferencedAssemblies.Add("System.Core.dll") | Out-Null
    $cp.ReferencedAssemblies.Add("System.Drawing.dll") | Out-Null
    $cp.ReferencedAssemblies.Add("System.Windows.Forms.dll") | Out-Null

    $provider = New-Object Microsoft.CSharp.CSharpCodeProvider
    $res = $provider.CompileAssemblyFromSource($cp, $Sources)
    if ($res.Errors.HasErrors) {
        $errLines = @()
        foreach ($e in $res.Errors) {
            if (-not $e.IsWarning) { $errLines += $e.ToString() }
        }
        throw ("C# compilation failed:`r`n" + ($errLines -join "`r`n"))
    }

    [string[]]$allArgs = @("--basedir", $Root)
    if ($ForwardArgs) { [string[]]$allArgs = $allArgs + [string[]]$ForwardArgs }

    $progType = $res.CompiledAssembly.GetType("SecondScreen.Program")
    $mainMethod = $progType.GetMethod("Main", [System.Reflection.BindingFlags]::Public -bor [System.Reflection.BindingFlags]::Static)
    $rc = $mainMethod.Invoke($null, [object[]]@(,$allArgs))
    exit ([int]$rc)
}
catch {
    $detail = $_.Exception.Message
    if ($_.Exception.InnerException) { $detail = $_.Exception.InnerException.Message }
    Show-ErrorBox "Second Screen Launch Error" $detail
    exit 1
}
