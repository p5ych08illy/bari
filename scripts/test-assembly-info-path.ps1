#requires -Version 7.0
[CmdletBinding()]
param([string] $BariPath = (Join-Path (Split-Path $PSScriptRoot) 'target/full/bari.dll'))

$ErrorActionPreference = 'Stop'
$BariPath = (Resolve-Path -LiteralPath $BariPath).Path
$testRoot = Join-Path (Split-Path $PSScriptRoot) ('tmp/assembly info ' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $testRoot 'src/app/Probe/cs'
New-Item -ItemType Directory -Path $source -Force | Out-Null

@'
---
suite: assembly info path smoke test
version: 1.0.0.0
csharp:
    target-framework: v10.0
nuget:
    package-reference: true
msbuild:
    version: Dotnet
    restore: true
modules:
    - name: app
      projects:
          - name: Probe
'@ | Set-Content -LiteralPath (Join-Path $testRoot 'suite.yaml')
'public sealed class Probe { }' | Set-Content -LiteralPath (Join-Path $source 'Probe.cs')

Push-Location $testRoot
try {
    if ([IO.Path]::GetExtension($BariPath) -eq '.dll') { & dotnet $BariPath --target release vs app }
    else { & $BariPath --target release vs app }
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate the assembly info fixture.' }

    $project = Join-Path $source 'Probe.csproj'
    if ($IsWindows) {
        # Keep NuGet assets per framework and revisit the first framework with the same inputs.
        # Its incremental build must use its own AssemblyInfo.cs after the other framework builds.
        foreach ($case in @(
            @{ Framework = 'net10.0'; Version = '1.10.0.0' }
            @{ Framework = 'net10.0-windows'; Version = '1.11.0.0' }
            @{ Framework = 'net10.0'; Version = '1.10.0.0' }
        )) {
            $framework = $case.Framework
            $properties = @(
                '-p:Configuration=Bari', '-p:Platform=Bari', '-p:AppendTargetFrameworkToOutputPath=true',
                "-p:TargetFramework=$framework", "-p:AssemblyVersion=$($case.Version)",
                "-p:MSBuildProjectExtensionsPath=$(Join-Path $testRoot "restore/$framework")/"
            )
            & dotnet restore $project @properties --nologo
            if ($LASTEXITCODE -ne 0) { throw "Restore failed for $framework." }
            & dotnet build $project @properties --no-restore --nologo
            if ($LASTEXITCODE -ne 0) { throw "Build failed for $framework." }
            $assembly = Join-Path $testRoot "target/app/$framework/Probe.dll"
            $version = [Reflection.AssemblyName]::GetAssemblyName($assembly).Version.ToString()
            if ($version -ne $case.Version) { throw "$framework built version $version; expected $($case.Version)." }
            $assemblyInfo = Join-Path $testRoot "target/tmp/app/Probe/$framework/Probe.AssemblyInfo.cs"
            if (-not (Test-Path -LiteralPath $assemblyInfo -PathType Leaf)) {
                throw "Expected framework-specific AssemblyInfo.cs at $assemblyInfo."
            }
        }
    }

    $targets = Join-Path $testRoot 'Directory.Build.targets'
    @'
<Project>
    <PropertyGroup>
        <IntermediateOutputPath>$(MSBuildThisFileDirectory)late-intermediates/</IntermediateOutputPath>
    </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $targets
    $expectedAssemblyInfo = Join-Path $testRoot 'late-intermediates/Probe.AssemblyInfo.cs'
    $assemblyInfo = & dotnet msbuild $project -nologo '-getProperty:GeneratedAssemblyInfoFile'
    if ($LASTEXITCODE -ne 0 -or $assemblyInfo -cne $expectedAssemblyInfo) {
        throw "Expected late intermediate path '$expectedAssemblyInfo', but MSBuild evaluated '$assemblyInfo'."
    }

    @'
<Project>
    <PropertyGroup>
        <GeneratedAssemblyInfoFile>custom/ExplicitAssemblyInfo.cs</GeneratedAssemblyInfoFile>
    </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $targets
    $assemblyInfo = & dotnet msbuild $project -nologo '-getProperty:GeneratedAssemblyInfoFile'
    if ($LASTEXITCODE -ne 0 -or $assemblyInfo -cne 'custom/ExplicitAssemblyInfo.cs') {
        throw "Expected MSBuild to retain the explicit path, but it evaluated '$assemblyInfo'."
    }

    Write-Host "Assembly info path tests passed. Results: $testRoot"
} finally { Pop-Location }
