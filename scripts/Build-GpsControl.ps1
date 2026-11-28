param(
    [switch] $WithTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'src'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The 64-bit .NET Framework C# compiler was not found.'
}

$versionSource = Get-Content -LiteralPath (Join-Path $source 'GpsUpdates.cs') -Raw -Encoding UTF8
$versionMatch = [regex]::Match($versionSource, '\[assembly: AssemblyFileVersion\("([0-9]+\.[0-9]+\.[0-9]+\.[0-9]+)"\)\]')
if (!$versionMatch.Success) {
    throw 'AssemblyFileVersion is missing from GpsUpdates.cs.'
}
$version = [version] $versionMatch.Groups[1].Value
$label = if ($version.Revision -ne 0) { $version.ToString(4) }
    elseif ($version.Minor -ne 0 -or $version.Build -ne 0) { $version.ToString(3) }
    else { $version.Major }

$output = Join-Path $root 'build'
[void] (New-Item -ItemType Directory -Path $output -Force)
$options = @(
    '/nologo', '/optimize+', '/codepage:65001',
    '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Runtime.Serialization.dll'
)
$sources = @('E4438CInstrument.cs', 'E4438CGpsControl.cs', 'GpsUpdates.cs', 'GpsUpdateDialog.cs') |
    ForEach-Object { Join-Path $source $_ }

$executable = Join-Path $output "E4438C_GPS_v$label.exe"
& $compiler @options /target:winexe "/out:$executable" @sources
if ($LASTEXITCODE -ne 0) {
    throw 'The control program did not compile.'
}
Get-Item -LiteralPath $executable

if ($WithTests) {
    $harness = Join-Path $output 'GpsControlCheck.exe'
    $testSource = Join-Path $root 'tests\GpsControlCheck.cs'
    & $compiler @options /target:exe /main:GpsControlCheck "/out:$harness" @sources $testSource
    if ($LASTEXITCODE -ne 0) {
        throw 'The test harness did not compile.'
    }
    Get-Item -LiteralPath $harness
}
