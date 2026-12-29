# Makes the portable zip and the installer in dist/. Both contain .NET, so nothing else has to be installed.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
[xml]$props = Get-Content "$root\Directory.Build.props"
$version = "$($props.Project.PropertyGroup.Version)".Trim()
# Only this run's own files; removed again at the end.
$work = New-Item -ItemType Directory "$root\dist\work-$(Get-Date -Format yyyyMMdd-HHmmss)"
$common = '-c', 'Release', '-r', 'win-x64', '--self-contained', '-p:DebugType=none', '-p:SatelliteResourceLanguages=en', '-v', 'q', '--nologo'

# One file for the portable version, single files for the installed one because that starts faster.
dotnet publish "$root\src\SteadyRec.App" @common -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "$work\portable\SteadyRec"
if ($LASTEXITCODE) { throw 'Publishing the portable version failed.' }
dotnet publish "$root\src\SteadyRec.App" @common -o "$work\files"
if ($LASTEXITCODE) { throw 'Publishing the installed version failed.' }
foreach ($to in "$work\portable\SteadyRec", "$work\files") { Copy-Item "$root\LICENSE", "$root\THIRD-PARTY-NOTICES.txt" $to }
Set-Content "$work\portable\SteadyRec\portable.txt" 'While this file is here, SteadyRec keeps its settings in this folder.'
Compress-Archive "$work\portable\SteadyRec" "$root\dist\SteadyRec-$version-portable.zip" -Force

dotnet build "$root\installer" --no-incremental -c Release -v q --nologo "-p:AppFiles=$work\files" "-p:AppVersion=$version" -o "$work\msi"
if ($LASTEXITCODE) { throw 'Building the installer failed.' }
Copy-Item "$work\msi\SteadyRec.msi" "$root\dist\SteadyRec-$version.msi" -Force
if ($work.Exists -and $work.Parent.FullName -eq "$root\dist") { Remove-Item -LiteralPath $work.FullName -Recurse }
Get-ChildItem "$root\dist" -File | ForEach-Object { "$($_.Name)  $([math]::Round($_.Length / 1MB, 1)) MB  SHA256 $((Get-FileHash $_).Hash)" }
