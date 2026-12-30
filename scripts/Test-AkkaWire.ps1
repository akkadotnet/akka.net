# Run after dotnet pack -c Release -o bin/nuget.
# Install the local tool and runtime in a clean consumer, without importing repo props
# or reusing a published Akka package with the same version.
param([string]$Packages = 'bin/nuget', [string]$BaseRevision)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false # Some builds must fail with a specific diagnostic.

function Invoke-WireBuildTest([string[]]$Arguments, [string]$ExpectedError, [string]$Contains) {
    Write-Host "dotnet $Arguments"
    $output = (& dotnet @Arguments 2>&1 | Out-String)
    $code = $LASTEXITCODE
    if ($ExpectedError) {
        if ($code -eq 0 -or !$output.Contains($ExpectedError)) {
            throw "Expected failure with $ExpectedError (exit $code)`n$output"
        }
        Write-Host ($output -split "\r?\n" | Where-Object { $_.Contains($ExpectedError) } | Select-Object -First 1)
    } elseif ($code -ne 0 -or ($Contains -and !$output.Contains($Contains))) {
        throw "Unexpected result (exit $code) from dotnet $Arguments`n$output"
    } elseif ($Arguments[0] -eq 'akka-wire' -or $Contains) {
        Write-Host $output.Trim()
    }
}

function Write-ReadingFixture([string]$Fields) {
    Set-Content Reading.cs @"
using Akka.Serialization.V2;
namespace Telemetry;

public interface IProtocol { }

[AkkaSerializable(Manifest = "reading")]
public sealed record Reading($Fields) : IProtocol;

[AkkaSerializer<IProtocol>("telemetry", 130001)]
public sealed partial class ReadingSerializer : AkkaSerializer;
"@
}

function Assert-BaselineText([string]$File, [string]$Expected) {
    $actual = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Resolve-Path $File)))
    if (!$actual.Equals($Expected)) {
        throw "Unexpected wire contract in $File`nExpected`n$Expected`nActual`n$actual"
    }
}

# A generator sees only the current checkout. Compare each project with the
# target parent of the PR merge too, so replacing both code and Shipped fails.
function Test-ProjectContracts([string]$Contracts, [string]$Revision) {
    $directory = Split-Path $Contracts -Parent
    $project = Join-Path $directory "$(Split-Path $directory -Leaf).csproj"
    $check = @('run', '--no-build', '-c', 'Release', '--project', 'src/core/Akka.Serialization.Tools',
               '--', 'check', $project, '--all')
    if (!$Revision) {
        Invoke-WireBuildTest $check -Contains 'Wire contracts verified.'
        return
    }

    $scratch = [IO.Directory]::CreateTempSubdirectory('akka-wire-base-')
    try {
        $archive = Join-Path $scratch.FullName 'Shipped.zip'
        $released = Join-Path $scratch.FullName 'Released'
        git archive --format=zip --output=$archive "${Revision}:$Contracts"
        if ($LASTEXITCODE -ne 0) { throw "Cannot export released contracts from $Revision" }
        Expand-Archive -Path $archive -DestinationPath $released
        # A newly enrolled project may have only Unshipped rows until its first release.
        if (Select-String -Path "$released/*.WireFormat.Shipped.txt" -Pattern '^\s*[^#\s]' -Quiet) {
            # TEMPORARY: remove this check once the change to the baseline format (#9423) is merged.
            # Until then the base revision can hold baselines in the old format, which the tool does
            # not read. Only the old format gives a field of a nested type a key below the field
            # number, such as 'field paid 1.2' or 'field batch 1[0].2'.
            if (Select-String -Path "$released/*.WireFormat.Shipped.txt" -Pattern '^field \S+ \d+[^\d\s]' -Quiet) {
                Write-Host "Skipped --against for ${Contracts}: $Revision has baselines in the format from before #9423."
            } else {
                $check += @('--against', $released)
            }
        }
        Invoke-WireBuildTest $check -Contains 'Wire contracts verified.'
    } finally {
        $scratch.Delete($true)
    }
}

if (!$BaseRevision -and $env:BUILD_REASON -eq 'PullRequest') {
    git rev-parse --verify 'HEAD^2' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Wire validation requires a PR merge checkout with both parents.' }
    $BaseRevision = 'HEAD^1'
}

# Include the base tree so deleting an entire WireContracts directory cannot opt a project out.
$current = @(git ls-files --cached --others --exclude-standard -- 'src/*/WireContracts/*.WireFormat.Shipped.txt')
if ($LASTEXITCODE -ne 0 -or !$current.Count) { throw 'Cannot find the production wire contracts.' }
$previous = @()
if ($BaseRevision) {
    $previous = @(git ls-tree -r --name-only $BaseRevision -- src | Where-Object { $_ -like '*/WireContracts/*.WireFormat.Shipped.txt' })
    if ($LASTEXITCODE -ne 0) { throw "Cannot read comparison revision $BaseRevision" }
}
$baseDirectories = @($previous | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
$directories = @(($current + $previous) | ForEach-Object { Split-Path $_ -Parent } | Sort-Object -Unique)
foreach ($directory in $directories) {
    $revision = if ($directory -in $baseDirectories) { $BaseRevision }
    Test-ProjectContracts ($directory -replace '\\', '/') $revision
}

$feed = (Resolve-Path $Packages).Path
$tool = @(Get-ChildItem $feed -Filter 'Akka.Serialization.Tools.*.nupkg')
if ($tool.Count -ne 1) { throw "Expected a single Akka.Serialization.Tools package in $feed" }
$version = $tool[0].Name -replace '^Akka\.Serialization\.Tools\.|\.nupkg$', ''
$cache = (dotnet nuget locals global-packages --list) -replace '^[^:]+:\s*', ''
$oldPackages = $env:NUGET_PACKAGES
$oldHome = $env:DOTNET_CLI_HOME
$work = [IO.Directory]::CreateTempSubdirectory('akka-wire-')
Push-Location ($work.CreateSubdirectory('Consumer').FullName)
try {
    $env:NUGET_PACKAGES = Join-Path $work.FullName 'packages'
    $env:DOTNET_CLI_HOME = Join-Path $work.FullName 'home'
    # All external dependencies came from the pack job's restore. Only the local
    # feed may supply our own packages, even when they are already in the cache.
    Set-Content NuGet.Config @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$([Security.SecurityElement]::Escape($feed))" />
    <add key="dependencies" value="$([Security.SecurityElement]::Escape($cache))" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="Akka" />
      <package pattern="Akka.Serialization.*" />
    </packageSource>
    <packageSource key="dependencies"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
    Set-Content Consumer.csproj @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <UseSharedCompilation>false</UseSharedCompilation>
    <CodePage>1252</CodePage>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Akka.Serialization.V2" Version="$version" />
  </ItemGroup>
</Project>
"@
    $build = @('build', '-c', 'Release', '--no-restore')
    $shipped = 'WireContracts/Telemetry.ReadingSerializer.WireFormat.Shipped.txt'
    $pending = 'WireContracts/Telemetry.ReadingSerializer.WireFormat.Unshipped.txt'
    $initial = "serializer-id = 130001`nmessage reading = Telemetry.Reading: map`nfield reading 1 = SeqNr: Int64 required`n"
    $addition = 'field reading 2 = TraceId: String nullable optional'
    $field = '[property: AkkaField(1)] long SeqNr'
    $optional = '[property: AkkaField(2)] string? TraceId'
    # Inspection must honor the compiler's other generators too.
    Set-Content OtherGenerator.cs @"
using System.Text.RegularExpressions;

internal static partial class Identifiers
{
    [GeneratedRegex("[a-z]+")]
    internal static partial Regex Identifier();
}
"@
    # A non-UTF-8 manifest must be decoded with the project's compiler code page.
    $accent = [char]0xE9
    Write-ReadingFixture $field
    $source = (Get-Content Reading.cs -Raw).Replace('Manifest = "reading"', "Manifest = ""r$($accent)ading""")
    [IO.File]::WriteAllText((Resolve-Path Reading.cs), $source, [Text.Encoding]::Latin1)
    Invoke-WireBuildTest @('new', 'tool-manifest')
    Invoke-WireBuildTest @('tool', 'install', 'Akka.Serialization.Tools', '--local', '--version', $version)
    Invoke-WireBuildTest @('restore')
    Invoke-WireBuildTest $build
    Invoke-WireBuildTest @('akka-wire', 'describe') -Contains 'field r%C3%A9ading 1 = SeqNr: Int64 required'
    Write-ReadingFixture $field
    Invoke-WireBuildTest @('akka-wire', 'describe') -Contains 'field reading 1 = SeqNr: Int64 required'
    Invoke-WireBuildTest @('akka-wire', 'check', '--all') -ExpectedError 'untracked'
    if (Test-Path WireContracts) { throw 'Inspection must leave a draft serializer untracked.' }
    Invoke-WireBuildTest @('akka-wire', 'init', '--serializer', '130001')
    Assert-BaselineText $shipped ''
    Assert-BaselineText $pending $initial
    Invoke-WireBuildTest @('akka-wire', 'promote')
    Assert-BaselineText $shipped $initial
    Assert-BaselineText $pending ''

    Copy-Item WireContracts Released -Recurse
    Write-ReadingFixture '[property: AkkaField(1)] int SeqNr'
    Invoke-WireBuildTest $build -ExpectedError 'AKKASG061'
    Invoke-WireBuildTest @('akka-wire', 'update') -ExpectedError 'AKKASG061'
    Assert-BaselineText $shipped $initial
    Assert-BaselineText $pending ''

    # An edit to both the code and the checked-in contract can fool a local build.
    [IO.File]::WriteAllText((Resolve-Path $shipped), $initial.Replace('Int64', 'Int32'))
    Invoke-WireBuildTest @('akka-wire', 'check', '--against', 'Released') -ExpectedError 'has changed'
    [IO.File]::WriteAllText((Resolve-Path $shipped), $initial)

    Write-ReadingFixture "$field, $optional"
    Invoke-WireBuildTest $build -ExpectedError 'AKKASG062'
    Invoke-WireBuildTest @('akka-wire', 'check') -ExpectedError 'AKKASG062'
    Invoke-WireBuildTest @('akka-wire', 'update', '--dry-run') -Contains "+ $addition"
    Assert-BaselineText $shipped $initial
    Assert-BaselineText $pending ''
    Invoke-WireBuildTest @('akka-wire', 'update')
    Assert-BaselineText $shipped $initial
    Assert-BaselineText $pending "$addition`n"
    Invoke-WireBuildTest $build

    Write-ReadingFixture "$optional, $field"
    Invoke-WireBuildTest @('akka-wire', 'update')
    Assert-BaselineText $pending "$addition`n"
    Invoke-WireBuildTest @('akka-wire', 'promote')
    Assert-BaselineText $shipped "$initial$addition`n"
    Assert-BaselineText $pending ''
    Invoke-WireBuildTest @('akka-wire', 'check')
    Invoke-WireBuildTest $build
    Invoke-WireBuildTest @('akka-wire', 'check', '--all', '--against', 'Released')
    # Both frameworks share WireContracts. A target-specific addition must fail
    # before any file is changed, including when previewing the update.
    (Get-Content Consumer.csproj -Raw).Replace('<TargetFramework>net10.0</TargetFramework>',
        '<TargetFrameworks>net10.0;net10.0-windows</TargetFrameworks>') | Set-Content Consumer.csproj
    Write-ReadingFixture @"
$field, $optional
#if !WINDOWS
, [property: AkkaField(3)] string? Platform
#endif

"@
    Invoke-WireBuildTest @('restore')
    Invoke-WireBuildTest @('akka-wire', 'update', '--dry-run') -ExpectedError 'changes differ between'
    Invoke-WireBuildTest @('akka-wire', 'update') -ExpectedError 'changes differ between'
    Assert-BaselineText $shipped "$initial$addition`n"
    Assert-BaselineText $pending ''
    Write-Host 'Akka wire package test passed.'
} finally {
    Pop-Location
    $env:NUGET_PACKAGES = $oldPackages
    $env:DOTNET_CLI_HOME = $oldHome
    $work.Delete($true)
}
