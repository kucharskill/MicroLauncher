$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw '.NET Framework 4.x compiler was not found.' }
$version = if ($env:MICRO_LAUNCHER_VERSION) { $env:MICRO_LAUNCHER_VERSION } else { '0.1.0-local' }
if ($version -notmatch '^\d+\.\d+\.\d+-(local|build\.\d+)$') { throw 'Invalid version' }
New-Item -ItemType Directory -Force "$PSScriptRoot\.tmp" | Out-Null
'[assembly: System.Reflection.AssemblyInformationalVersion("' + $version + '")]' | Set-Content "$PSScriptRoot\.tmp\Version.cs" -Encoding ascii
& $compiler /nologo /target:exe /platform:anycpu /optimize+ /win32manifest:"$PSScriptRoot\Launcher.manifest" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /out:"$PSScriptRoot\micro-launcher.exe" "$PSScriptRoot\Launcher.cs" "$PSScriptRoot\Updater.cs" "$PSScriptRoot\.tmp\Version.cs"
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
