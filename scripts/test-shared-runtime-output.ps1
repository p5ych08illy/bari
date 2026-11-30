#requires -Version 7.0
[CmdletBinding()]
param([string] $BariPath = (Join-Path (Split-Path $PSScriptRoot) 'target/full/bari.dll'))

$ErrorActionPreference = 'Stop'
$BariPath = (Resolve-Path -LiteralPath $BariPath).Path
$testRoot = Join-Path (Split-Path $PSScriptRoot) ('tmp/shared output ' + [guid]::NewGuid().ToString('N'))
$project = Join-Path $testRoot 'src/app/Smoke/cs'
$otherProject = Join-Path $testRoot 'src/app/Other/cs'
New-Item -ItemType Directory -Path $project, $otherProject -Force | Out-Null

@'
---
suite: shared runtime output smoke test
version: 1.0.0
csharp:
    target-framework: v10.0
    use-wpf: true
    self-contained: true
    defines:
        - when debug:
            - DEBUG
nuget:
    package-reference: true
msbuild:
    version: Dotnet
    restore: true
goals:
    - name: debug-x64
      incorporates: [debug, x64]
    - name: release-x64
      incorporates: [release, x64]
modules:
    - name: app
      projects:
        - name: Smoke
          type: executable
        - name: Other
          type: library
products:
    - name: main
      modules:
        - app
'@ | Set-Content -LiteralPath (Join-Path $testRoot 'suite.yaml')

@'
using System;

internal static class Program
{
    private static void Main()
    {
#if DEBUG
        Console.WriteLine("Debug");
#else
        Console.WriteLine("Release");
#endif
    }
}
'@ | Set-Content -LiteralPath (Join-Path $project 'Program.cs')
'public static class Other { }' | Set-Content -LiteralPath (Join-Path $otherProject 'Other.cs')

function Invoke-FixtureBuild([string] $Goal, [string] $Target, [string] $LogName, [switch] $ExpectFailure) {
    $PSNativeCommandUseErrorActionPreference = $false
    $buildLog = Join-Path $testRoot "$LogName.log"
    $arguments = @('--target', $Goal, '-v', 'build', $Target)
    if ([IO.Path]::GetExtension($BariPath) -eq '.dll') { & dotnet $BariPath @arguments *> $buildLog }
    else { & $BariPath @arguments *> $buildLog }
    if (($LASTEXITCODE -ne 0) -ne $ExpectFailure.IsPresent) { throw "Unexpected Bari exit code $LASTEXITCODE. See $buildLog" }
    return $buildLog
}

function Test-Build([int] $Step, [string] $Mode, [bool] $CacheHit, [bool] $SelfContained = ($Mode -eq 'Release')) {
    $goal = $Mode.ToLowerInvariant() + '-x64'
    $buildLog = Invoke-FixtureBuild $goal main "build-$Step-$goal"
    $restored = Select-String -LiteralPath $buildLog -Pattern 'Restoring cached build outputs for .*MSBuildRunner' -Quiet
    if ($restored -ne $CacheHit) { throw "Unexpected MSBuild cache status. See $buildLog" }

    foreach ($output in @('target/app', 'target/main')) {
        $config = Get-Content -LiteralPath "$output/Smoke.runtimeconfig.json" -Raw | ConvertFrom-Json
        if (($null -ne $config.runtimeOptions.includedFrameworks) -ne $SelfContained) {
            throw "Unexpected runtime mode in $output at step $Step"
        }
        foreach ($name in @('hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll',
            'clrjit.dll', 'System.Console.dll', 'PresentationFramework.dll')) {
            if ((Test-Path -LiteralPath "$output/$name") -ne $SelfContained) {
                throw "Unexpected $name state in $output at step $Step"
            }
        }
        $message = & "$output/Smoke.exe"
        if ($LASTEXITCODE -ne 0 -or $message -cne $Mode) { throw "The $output executable failed at step $Step" }
    }
    Write-Host "$Step $Mode (MSBuild cache hit: $CacheHit, self-contained: $SelfContained)"
}

function Test-TargetedUpgrade {
    $null = Invoke-FixtureBuild debug-x64 app.Other 'legacy-other'
    $otherDll = 'target/app/Other.dll'
    $otherHash = (Get-FileHash -LiteralPath $otherDll).Hash
    # Simulate the pre-manifest state, preserving actual artifacts from an independent project.
    $statePath = 'target/.bari-output/msbuild/app/files.json'
    if (Test-Path -LiteralPath $statePath) {
        Remove-Item -LiteralPath $statePath
    }
    'manual module companion' | Set-Content -LiteralPath target/app/module-note.txt

    $program = Join-Path $project 'Program.cs'
    $original = [IO.File]::ReadAllBytes($program)
    try {
        Add-Content -LiteralPath $program -Value '#error Expected compile failure for the targeted upgrade regression'
        $failedLog = Invoke-FixtureBuild debug-x64 app.Smoke 'failed-targeted-upgrade' -ExpectFailure
        if (-not (Select-String -LiteralPath $failedLog -Pattern 'error CS1029' -Quiet)) {
            throw "The build failed before reaching the expected compiler error. See $failedLog"
        }
        Assert-UnownedModuleFiles $otherDll $otherHash
    } finally {
        [IO.File]::WriteAllBytes($program, $original)
    }

    $null = Invoke-FixtureBuild debug-x64 app.Smoke 'recovered-targeted-upgrade'
    Assert-UnownedModuleFiles $otherDll $otherHash
}

function Assert-UnownedModuleFiles([string] $OtherDll, [string] $OtherHash) {
    if (-not (Test-Path -LiteralPath $OtherDll -PathType Leaf) -or
        (Get-FileHash -LiteralPath $OtherDll).Hash -ne $OtherHash -or
        -not (Test-Path -LiteralPath 'target/app/module-note.txt' -PathType Leaf) -or
        (Get-Content -LiteralPath 'target/app/module-note.txt') -cne 'manual module companion') {
        throw 'The targeted upgrade changed files belonging to a sibling project or the user.'
    }
}

function Set-IncompleteSnapshot {
    $cacheDir = @(Get-ChildItem -LiteralPath 'cache/debug-x64' -Directory -Filter 'Bari.Plugins.VsCore.Build.MSBuildRunner__main__*')
    if ($cacheDir.Count -ne 1) { throw 'Expected one MSBuild cache entry for the Debug product.' }
    $names = Join-Path $cacheDir[0].FullName '.names'
    if ((Get-Item -LiteralPath $names).Length -eq 0) { throw 'Expected a populated MSBuild snapshot.' }

    # Keep the fingerprint and payloads to simulate an interrupted write of the output list.
    [IO.File]::WriteAllBytes($names, [byte[]]@())
    $statePath = 'target/.bari-output/msbuild/app/files.json'
    # The old writer could leave a pending manifest even for a framework-dependent build.
    $null = New-Item -Path (Split-Path -Parent $statePath) -ItemType Directory -Force
    @{
        Goal = 'debug-x64'
        InProgress = $true
        Files = @('Smoke.dll')
    } | ConvertTo-Json | Set-Content -LiteralPath $statePath
}

Push-Location $testRoot
try {
    Test-TargetedUpgrade
    Test-Build 1 Debug $false
    'user file' | Set-Content -LiteralPath target/main/keep.txt
    Test-Build 2 Release $false

    # Keep the complete self-contained product and its real .deps.json runtime-pack inventory.
    # Only remove Bari's ownership manifests to simulate a legacy Release output.
    Remove-Item -LiteralPath 'target/.bari-output/msbuild/app/files.json', 'target/.bari-output/product/main/files.json'
    Test-Build 3 Debug $true
    Test-Build 4 Release $true
    Test-Build 5 Debug $true

    Set-IncompleteSnapshot
    Test-Build 6 Debug $false
    if ((Get-Content -LiteralPath target/app/module-note.txt) -cne 'manual module companion') {
        throw 'Interrupted cache recovery changed the manual module companion.'
    }

    # Change a source file to force real builds in both directions as well.
    Add-Content -LiteralPath (Join-Path $project 'Program.cs') -Value '// Force recompilation.'
    Test-Build 7 Release $false
    Test-Build 8 Debug $false
    Test-Build 9 Release $true

    # The runtime layout can change without a different Bari goal name.
    $suite = Join-Path $testRoot 'suite.yaml'
    (Get-Content -LiteralPath $suite -Raw).Replace('self-contained: true', 'self-contained: false') |
        Set-Content -LiteralPath $suite
    Test-Build 10 Release $false $false
    if ((Get-Content -LiteralPath target/main/keep.txt) -cne 'user file') { throw 'A file outside the copy manifest was changed.' }
    Write-Host "Shared output runtime tests passed. Results: $testRoot"
} finally {
    Pop-Location
}
