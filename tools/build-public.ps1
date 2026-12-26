# Builds the public edition («Midi Charts AutoEditor»): the only zip that may be handed out.
# It leaves out what tools\public\..., Services\Edition.cs and the csproj list, adds the licences, and
# refuses to finish if something private is still inside.
#
#   powershell -ExecutionPolicy Bypass -File tools\build-public.ps1 [-OutRoot folder] [-PrivateWords "a,b"]
param(
    [string]$OutRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) "Release\public"),
    [string]$PrivateWords = "$env:USERNAME"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repo "MidiLyricEditor\MidiLyricEditor.csproj"
$highway = Join-Path $repo "MidiLyricEditor\Assets\Highway"
$public = Join-Path $PSScriptRoot "public"
$version = (([xml](Get-Content $proj)).Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

$dest = Join-Path $OutRoot "MidiChartsAutoEditor"
$zip = Join-Path $OutRoot "MidiChartsAutoEditor-$version-win64.zip"
if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
New-Item -ItemType Directory -Path $dest -Force | Out-Null

dotnet publish $proj -c Release -r win-x64 --self-contained true -p:PublicEdition=true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:SatelliteResourceLanguages=en `
    "-p:PathMap=$repo=/src" -o $dest | Select-String -Pattern "error" | Select-Object -First 5
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
Rename-Item (Join-Path $dest "MidiLyricEditor.exe") "MidiChartsAutoEditor.exe"
Get-ChildItem $dest -Filter *.dylib -File | Remove-Item -Force

$utf8 = New-Object System.Text.UTF8Encoding $true
[IO.File]::WriteAllText((Join-Path $dest "portable.txt"), "Los ajustes se guardan en la carpeta data, junto al programa.", $utf8)
$readme = [IO.File]::ReadAllText((Join-Path $public "LEEME.txt")).Replace("{0}", $version)
[IO.File]::WriteAllText((Join-Path $dest "LEEME.txt"), $readme, $utf8)
Copy-Item (Join-Path $public "AVISOS-TERCEROS.txt") $dest
Copy-Item (Join-Path $public "LICENSE") (Join-Path $dest "LICENSE.txt")
Copy-Item (Join-Path $public "NOTICE") (Join-Path $dest "NOTICE.txt")
Copy-Item (Join-Path $public "LICENSE-MODELS.md") $dest
$lic = Join-Path $dest "licencias"
Copy-Item (Join-Path $public "licencias") $lic -Recurse
Copy-Item (Join-Path $highway "LICENSE-YARG.txt") (Join-Path $lic "YARG-LGPL-3.0.txt")
Copy-Item (Join-Path $highway "CREDITS.txt") (Join-Path $lic "YARG-cambios.txt")
New-Item -ItemType Directory (Join-Path $dest "texturas") | Out-Null
Copy-Item (Join-Path $highway "*.png") (Join-Path $dest "texturas")

# ── nothing private inside ──
$files = Get-ChildItem $dest -Recurse -File
$bad = $files | Where-Object { $_.Extension -in ".pdb", ".token", ".ogg", ".mp3", ".mid", ".chart" -or
    $_.Name -in "msbass.py" -or $_.FullName -match "__pycache__|\\MidiChartsAutoEditor\\data\\" }
if ($bad) { throw "No puede ir en la edición pública: $(($bad.Name) -join ', ')" }
$words = @($PrivateWords -split "," | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -ge 4 })
$dll = Join-Path $repo "MidiLyricEditor\obj\Release\net8.0-windows\win-x64\MidiLyricEditor.dll"   # compressed inside the exe
foreach ($f in @($files) + (Get-Item $dll)) {
    $bytes = [IO.File]::ReadAllBytes($f.FullName)
    $texts = [Text.Encoding]::GetEncoding(28591).GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes)
    foreach ($w in $words) {
        foreach ($t in $texts) {
            if ($t.IndexOf($w, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "Dato personal en $($f.Name)" }
        }
    }
}

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $dest -DestinationPath $zip -CompressionLevel Optimal
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
[IO.File]::WriteAllText("$zip.sha256", ("{0}  {1}`n" -f $sha, (Split-Path $zip -Leaf)))
"zip:    $zip ({0:N1} MB)" -f ((Get-Item $zip).Length / 1MB)
"sha256: $sha"
