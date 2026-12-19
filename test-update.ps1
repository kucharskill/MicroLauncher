$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot ('.tmp\update ' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$source = Join-Path $PSScriptRoot 'micro-launcher.exe'
$exe = Join-Path $root 'demo.exe'
Copy-Item $source $exe
# Simulate a different build without requiring a previous release.
$stream = [IO.File]::OpenWrite($exe)
$stream.Position = $stream.Length
$stream.WriteByte(0)
$stream.Dispose()
$initial = (Get-FileHash $exe).Hash
$expected = (Get-FileHash $source).Hash
Set-Content "$root\demo_init.js" 'setTimeout(() => process.exit(23), 1500)' -Encoding ascii
function Test-Launch([string]$hash) {
    $p = Start-Process $exe -WindowStyle Hidden -PassThru
    if (!$p.WaitForExit(15000) -or $p.ExitCode -ne 23) { throw 'Application startup failed' }
    if ((Get-FileHash $exe).Hash -ne $hash) { throw 'Unexpected installed executable' }
}
Test-Launch $initial
if (!(Test-Path "$exe.update")) { throw 'Missing update check marker' }
@{updatePath="$root\demo_init.js"} | ConvertTo-Json | Set-Content "$root\demo.json" -Encoding utf8
Test-Launch $initial
@{updatePath=$source} | ConvertTo-Json | Set-Content "$root\demo.json" -Encoding utf8
Test-Launch $expected
Test-Launch $expected
if (Get-ChildItem "$root\*.previous","$root\*.new") { throw 'Update leftovers found' }
Write-Output 'PASS: renamed executable, first launch, invalid update, replacement and next launch'
