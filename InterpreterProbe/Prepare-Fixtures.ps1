param([switch]$TestWindows, [ValidateSet('netstandard2.1','net9.0','net7.0')][string]$FixtureTarget='netstandard2.1')
$ErrorActionPreference='Stop'
Set-Location -LiteralPath $PSScriptRoot
function Run-Dotnet { & dotnet @args; if ($LASTEXITCODE) { throw "dotnet failed: $LASTEXITCODE" } }
foreach ($d in 'Generated/Absent','Generated/Right','Generated/Wrong','Generated/TooLarge') { [void](New-Item -ItemType Directory -Force $d) }
$fn='AirspirePair.zip'
if (Test-Path -LiteralPath "Generated/Absent/$fn") { throw 'Absent fixture folder must be empty.' }
Run-Dotnet build Entry/Pair.csproj -c Release --configfile NuGet.Config
$compiled=Join-Path $PSScriptRoot "Entry/bin/Release/$FixtureTarget"
$stream=[IO.MemoryStream]::new()
try {
    $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$true)
    try {
        foreach ($name in 'AirspireSyntheticEntry.dll','AirspireSyntheticDependency.dll') {
            $bytes=[IO.File]::ReadAllBytes((Join-Path $compiled $name))
            if ($bytes.Length -lt 3 -or $bytes.Length -gt 65536) { throw "Unexpected size: $name" }
            $entry=$zip.CreateEntry($name,[IO.Compression.CompressionLevel]::NoCompression)
            $entry.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $output=$entry.Open()
            try { $output.Write($bytes,0,$bytes.Length) } finally { $output.Dispose() }
        }
    } finally { $zip.Dispose() }
    if ($stream.Length -gt 65536) { throw 'Pair archive exceeds the pinned loader limit' }
    [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "Generated/Right/$fn"),$stream.ToArray())
} finally { $stream.Dispose() }
$hash=(Get-FileHash -LiteralPath "Generated/Right/$fn" -Algorithm SHA256).Hash
$src=Get-Content -Raw -LiteralPath PinnedLoader.cs.in
if ([regex]::Matches($src,'__DIGEST__').Count -ne 1) { throw 'Expected one pin placeholder.' }
Set-Content -Encoding utf8 -LiteralPath Generated/PinnedLoader.cs -Value $src.Replace('__DIGEST__',$hash)
Set-Content -Encoding utf8 -LiteralPath "Generated/Wrong/$fn" -Value 'Not the original fixture.'
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "Generated/TooLarge/$fn"), [byte[]]::new(65537))
Write-Output "Pinned SHA256: $hash"
if ($TestWindows) {
    Run-Dotnet build Desktop/Desktop.csproj -c Release --configfile NuGet.Config
    Run-Dotnet run --no-build --project Desktop/Desktop.csproj -c Release -- (Join-Path $PSScriptRoot 'Generated')
}
