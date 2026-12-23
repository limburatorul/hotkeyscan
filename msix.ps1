# Packs dist\HotkeyScan.exe (dotnet publish -c Release -o dist first) and the hook from native\bin into store\HotkeyScan-<version>.msix for the Microsoft Store.
# The Store signs the package itself. MSIX_IDENTITY / MSIX_PUBLISHER / MSIX_NAME override the defaults
# (Partner Center's Product identity page for the reserved name).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$version = (Get-Item "$root\dist\HotkeyScan.exe").VersionInfo.ProductVersion -replace '[+-].*$', ''
$fill = @{
  IDENTITY          = if ($env:MSIX_IDENTITY) { $env:MSIX_IDENTITY } else { 'ProtagonistLabs.HotkeyScan' }
  PUBLISHER         = if ($env:MSIX_PUBLISHER) { $env:MSIX_PUBLISHER } else { 'CN=C4032B21-C98C-427C-8800-A733AAC42CA2' }
  PUBLISHER_DISPLAY = 'Protagonist Labs'
  DISPLAY_NAME      = if ($env:MSIX_NAME) { $env:MSIX_NAME } else { 'HotkeyScan' }
  VERSION           = "$version.0"   # the Store wants the fourth part 0
}
$manifest = [regex]::Replace((Get-Content "$root\appx\AppxManifest.xml" -Raw), '\$\{(\w+)\}',
  { param($m) [Security.SecurityElement]::Escape($fill[$m.Groups[1].Value]) })
$stage = "$root\store\stage"
New-Item -ItemType Directory -Force $stage | Out-Null
[IO.File]::WriteAllText("$stage\AppxManifest.xml", $manifest)

$lines = @('[Files]', "`"$stage\AppxManifest.xml`" `"AppxManifest.xml`"", "`"$root\dist\HotkeyScan.exe`" `"HotkeyScan.exe`"")
foreach ($f in "hook64.dll", "hook32.dll", "host32.exe") { $lines += "`"$root\native\bin\$f`" `"$f`"" }
foreach ($f in Get-ChildItem "$root\appx\*.png") { $lines += "`"$($f.FullName)`" `"assets\$($f.Name)`"" }
[IO.File]::WriteAllLines("$stage\mapping.txt", $lines)

$kit = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Directory -Filter '10.*' | Sort-Object Name | Select-Object -Last 1
$out = "$root\store\HotkeyScan-$version.msix"
& "$($kit.FullName)\x64\makeappx.exe" pack /o /f "$stage\mapping.txt" /p $out
if ($LASTEXITCODE) { exit $LASTEXITCODE }
"$out`n$($fill.IDENTITY) $($fill.VERSION) $($fill.PUBLISHER)"
