param([string]$GamePath = (Join-Path $env:USERPROFILE 'agent-tools\vsref1227'))
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Flocks/Flocks.csproj'
& dotnet build $project -c Release "-p:VINTAGE_STORY=$GamePath" -warnaserror
if ($LASTEXITCODE -ne 0) { throw 'Build failed; no release packaged.' }
$info = Get-Content -Raw (Join-Path $PSScriptRoot 'Flocks/modinfo.json') | ConvertFrom-Json
$out = Join-Path $PSScriptRoot 'Flocks/bin/Release'
$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$archive = Join-Path $dist "flocks_$($info.version).zip"
# the sound credits travel with the mod: the CC BY-SA and CC BY recordings need their attributions alongside them
$files = @('modinfo.json','Flocks.dll','Flocks.pdb') | % { @{ Path = (Join-Path $out $_); Name = $_ } }
$assets = Join-Path $out 'assets'
$files += Get-ChildItem -LiteralPath $assets -Recurse -File | % { @{ Path = $_.FullName; Name = 'assets/' + $_.FullName.Substring($assets.Length + 1) } }
$files += @{ Path = (Join-Path $PSScriptRoot 'CREDITS.md'); Name = 'CREDITS.md' }
# Compress-Archive in Windows PowerShell 5.1 writes entry names with backslashes, which unzip on macOS and Linux take literally; zip paths must use '/'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
if (Test-Path $archive) { Remove-Item $archive }
$zip = [System.IO.Compression.ZipFile]::Open($archive, 'Create')
try {
    foreach ($f in $files) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.Path, ($f.Name -replace '\\', '/'), 'Optimal') | Out-Null
    }
} finally { $zip.Dispose() }
Get-Item $archive
