$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\build.ps1"
$nodeBinary = (Get-Command node.exe -ErrorAction Stop).Source
$testRoot = Join-Path $PSScriptRoot ('.tmp\test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
$originalPath = $env:PATH
$savedNodeEnvironment = @{}
foreach ($name in @('NPM_CONFIG_PREFIX', 'NPM_CONFIG_USERCONFIG', 'NPM_CONFIG_CACHE', 'NODE_PATH')) {
    $savedNodeEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, (Join-Path $testRoot "inherited-$name"))
}
$launched = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
function Assert($condition, $message) { if (-not $condition) { throw $message } }
function Wait-Result($file) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path -LiteralPath $file)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "No result: $file" }
        Start-Sleep -Milliseconds 100
    }
    Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
}
function Start-Case($name, $entry, $body, $localNode = $false) {
    $case = Join-Path $testRoot $name
    New-Item -ItemType Directory -Path "$case\apps" -Force | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot\micro-launcher.exe" -Destination "$case\$name.exe"
    $file = Join-Path "$case\apps" $entry
    New-Item -ItemType Directory -Path (Split-Path $file) -Force | Out-Null
    Set-Content -LiteralPath $file -Value $body -Encoding utf8
    if ($localNode) {
        New-Item -ItemType Directory -Path "$case\bin\node" -Force | Out-Null
        Copy-Item -LiteralPath $nodeBinary -Destination "$case\bin\node\node.exe"
    }
    $p = Start-Process -FilePath "$case\$name.exe" -ArgumentList '"argument with spaces"', '"quote\"inside"' -PassThru -WindowStyle Hidden
    $launched.Add($p)
    return @{ Process = $p; Directory = $case }
}
$body = @'
const fs = require('fs');
const path = require('path');
const result = { appName: process.env.appName, appPath: process.env.appPath, execPath: process.execPath, path: process.env.PATH, cwd: process.cwd(), args: process.argv.slice(2) };
result.npm = {prefix:process.env.NPM_CONFIG_PREFIX, userconfig:process.env.NPM_CONFIG_USERCONFIG, cache:process.env.NPM_CONFIG_CACHE, nodePath:process.env.NODE_PATH};
fs.writeFileSync(path.join(process.cwd(), 'result.json'), JSON.stringify(result));
setTimeout(() => process.exit(23), 500);
'@
try {
    $env:PATH = (Split-Path $nodeBinary) + ';' + $originalPath
    $c = Start-Case 'filecase' 'filecase_init.js' $body $true
    $r = Wait-Result "$($c.Directory)\result.json"
    Assert ($r.appName -eq 'filecase_init') 'appName'
    Assert ($r.execPath -eq "$($c.Directory)\bin\node\node.exe") 'Local Node does not take precedence'
    Assert ($r.path.StartsWith("$($c.Directory)\bin\node;$($c.Directory)\apps;")) 'PATH order'
    Assert ($r.npm.prefix -eq "$($c.Directory)\bin\node") 'Portable npm prefix'
    Assert ($r.npm.userconfig -eq "$($c.Directory)\bin\node\.npmrc") 'Portable npm user configuration'
    Assert ($r.npm.nodePath -eq "$($c.Directory)\bin\node\node_modules") 'Portable NODE_PATH'
    Assert ($r.npm.cache -eq (Join-Path ([IO.Path]::GetTempPath()) 'nodeLauncher\npm-cache')) 'npm cache in Windows temp'
    Assert ($r.args[0] -eq 'argument with spaces' -and $r.args[1] -eq 'quote"inside') 'Arguments'
    Assert ($c.Process.WaitForExit(15000)) 'Launcher did not exit'
    Assert ($c.Process.ExitCode -eq 23) 'Exit code'
    Write-Output 'PASS: JS file, local Node, PATH, arguments, exit code'

    $c = Start-Case 'foldercase' 'foldercase_init\index.js' $body
    $r = Wait-Result "$($c.Directory)\result.json"
    Assert ($r.appPath -eq "$($c.Directory)\apps\foldercase_init") 'Directory appPath'
    Assert ($r.npm.prefix -eq $env:NPM_CONFIG_PREFIX) 'PATH Node npm prefix was changed'
    Assert ($r.npm.userconfig -eq $env:NPM_CONFIG_USERCONFIG) 'PATH Node npm user configuration was changed'
    Assert ($r.npm.cache -eq $env:NPM_CONFIG_CACHE) 'PATH Node npm cache was changed'
    Assert ($r.npm.nodePath -eq $env:NODE_PATH) 'PATH Node NODE_PATH was changed'
    Assert ($c.Process.WaitForExit(15000)) 'Directory index.js'
    Assert ($c.Process.ExitCode -eq 23) 'Directory exit code'
    Write-Output 'PASS: directory with index.js and Node from PATH'

    $case = Join-Path $testRoot 'packagecase'
    New-Item -ItemType Directory -Path "$case\apps\packagecase_init" -Force | Out-Null
    Set-Content -LiteralPath "$case\apps\packagecase_init\package.json" -Value '{"main":"entry.js"}' -Encoding ascii
    $c = Start-Case 'packagecase' 'packagecase_init\entry.js' $body
    $null = Wait-Result "$($c.Directory)\result.json"
    Assert ($c.Process.WaitForExit(15000)) 'Directory package.json'
    Assert ($c.Process.ExitCode -eq 23) 'package.json exit code'
    Write-Output 'PASS: directory with package.json/main'

    $pathApp = Join-Path $testRoot 'path-app'
    New-Item -ItemType Directory -Path $pathApp -Force | Out-Null
    Set-Content -LiteralPath "$pathApp\pathcase_init.js" -Value $body -Encoding utf8
    $env:PATH = (Split-Path $nodeBinary) + ';' + $pathApp + ';' + $originalPath
    $case = Join-Path $testRoot 'pathcase'
    New-Item -ItemType Directory -Path $case -Force | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot\micro-launcher.exe" -Destination "$case\pathcase.exe"
    $p = Start-Process -FilePath "$case\pathcase.exe" -PassThru -WindowStyle Hidden
    $launched.Add($p)
    $r = Wait-Result "$case\result.json"
    Assert ($r.appPath -eq "$pathApp\pathcase_init.js") 'Application from PATH'
    Assert ($p.WaitForExit(15000)) 'Application from PATH did not exit'
    Assert ($p.ExitCode -eq 23) 'PATH application exit code'
    Write-Output 'PASS: application found in PATH'

    $killBody = @'
const fs = require('fs'); const path = require('path');
const child = require('child_process').spawn(process.execPath, ['-e', 'setInterval(()=>{},1000)'], {stdio:'ignore', windowsHide:true});
fs.writeFileSync(path.join(process.cwd(),'result.json'),JSON.stringify({pid:process.pid,child:child.pid}));
setInterval(()=>{},1000);
'@
    $c = Start-Case 'killcase' 'killcase_init.js' $killBody
    $r = Wait-Result "$($c.Directory)\result.json"
    $rootNode = Get-Process -Id $r.pid
    $childNode = Get-Process -Id $r.child
    $duplicate = Start-Process -FilePath "$($c.Directory)\killcase.exe" -PassThru -WindowStyle Hidden
    $launched.Add($duplicate)
    Assert ($duplicate.WaitForExit(5000)) 'Duplicate instance was not blocked'
    Assert ($duplicate.ExitCode -eq 0) 'Duplicate instance exit code'
    Assert (-not $rootNode.HasExited) 'Duplicate instance affected the original Node'
    Write-Output 'PASS: multiple instances are blocked by default'
    $c.Process.Kill()
    Assert ($rootNode.WaitForExit(10000)) 'Node remained after killing EXE'
    Assert ($childNode.WaitForExit(10000)) 'Child remained after killing EXE'
    Write-Output 'PASS: killing EXE terminates Node and its child'

    $normalBody = $killBody + "`nsetTimeout(()=>process.exit(19), 1500);"
    $c = Start-Case 'normalcase' 'normalcase_init.js' $normalBody
    $r = Wait-Result "$($c.Directory)\result.json"
    $childNode = Get-Process -Id $r.child
    Assert ($c.Process.WaitForExit(15000)) 'Normal Node exit did not terminate EXE'
    Assert ($c.Process.ExitCode -eq 19) 'Node exit code with child'
    Assert ($childNode.WaitForExit(10000)) 'Child remained after normal Node exit'
    Write-Output 'PASS: normal Node exit terminates EXE and remaining child'

    $multiDirectory = Join-Path $testRoot 'multicase'
    New-Item -ItemType Directory -Path "$multiDirectory\apps\multicase_init" -Force | Out-Null
    Set-Content -LiteralPath "$multiDirectory\apps\multicase_init\config.json" -Value '{"multicase":{"multipleInstances":true}}' -Encoding ascii
    Add-Type -AssemblyName System.Drawing
    $iconStream = [IO.File]::Create("$multiDirectory\apps\multicase_init\icon.ico")
    try { [Drawing.SystemIcons]::Information.Save($iconStream) } finally { $iconStream.Dispose() }
    $multiBody = @'
const fs = require('fs'); const path = require('path');
fs.appendFileSync(path.join(process.cwd(),'started.log'),process.pid+'\n');
fs.writeFileSync(path.join(process.cwd(),'result.json'),JSON.stringify({pid:process.pid}));
setInterval(()=>{},1000);
'@
    $c = Start-Case 'multicase' 'multicase_init\index.js' $multiBody
    $null = Wait-Result "$($c.Directory)\result.json"
    $second = Start-Process -FilePath "$($c.Directory)\multicase.exe" -PassThru -WindowStyle Hidden
    $launched.Add($second)
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (@(Get-Content -LiteralPath "$multiDirectory\started.log").Count -lt 2) {
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Second configured instance did not start' }
        Start-Sleep -Milliseconds 100
    }
    Assert (-not $c.Process.HasExited -and -not $second.HasExited) 'Configured instances did not stay alive'
    $c.Process.Kill()
    $second.Kill()
    Write-Output 'PASS: application directory config enables multiple instances and custom ICO loads'

    $configTest = {
    param([string]$projectRoot, [string]$testRoot)
    $ErrorActionPreference = 'Stop'
    function Assert($condition, $message) { if (-not $condition) { throw $message } }
    $assembly = [Reflection.Assembly]::LoadFile("$projectRoot\micro-launcher.exe")
    # Exercise registry persistence without touching the actual Windows sign-in key.
    $key = 'Software\MicroLauncher-Test-' + [guid]::NewGuid().ToString('N')
    $type = $assembly.GetType('Launcher+StartupPreferences', $true)
    $flags = [Reflection.BindingFlags]'Instance,NonPublic'
    $read = $type.GetMethod('WithWindows', $flags)
    $write = $type.GetMethod('SetWithWindows', $flags)
    $path = [string](Join-Path $testRoot 'first app\demo.exe')
    $other = [string](Join-Path $testRoot 'second app\demo.exe')
    $first = [Activator]::CreateInstance($type, $flags, $null, @($path, $key), $null)
    $second = [Activator]::CreateInstance($type, $flags, $null, @($other, $key), $null)
    try {
        Assert (!$read.Invoke($first, $null)) 'Autostart must default to off'
        $write.Invoke($first, @($true))
        Assert ($read.Invoke($first, $null) -and !$read.Invoke($second, $null)) 'Autostart leaked across paths'
        $entry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($key)
        try { Assert ($entry.GetValue($entry.GetValueNames()[0]) -eq ('"' + $path + '"')) 'Invalid startup command' }
        finally { $entry.Dispose() }
        $write.Invoke($second, @($true))
        $write.Invoke($first, @($false))
        Assert (!$read.Invoke($first, $null) -and $read.Invoke($second, $null)) 'Autostart removal affected another copy'
        Write-Output 'PASS: independent sign-in options and quoted paths'
    } finally { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($key, $false) }
    $launcherType = $assembly.GetType('Launcher')
    $configMethod = $launcherType.GetMethod('ReadConfiguration', [Reflection.BindingFlags]'Static,NonPublic')
    $configDirectory = Join-Path $testRoot 'config-checks'
    New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
    function Read-Config { $configMethod.Invoke($null, [object[]]@([string]$configDirectory, 'sample')) }
    function Config-Value($name) { $value = Read-Config; $value.GetType().GetField($name, [Reflection.BindingFlags]'Instance,NonPublic').GetValue($value) }
    Assert (-not (Config-Value 'MultipleInstances')) 'Missing config default'
    Assert ((Config-Value 'ExitTimeout') -eq 5000) 'Default exitTimeout'
    foreach ($json in @('{}', '{"other":{"multipleInstances":true}}', '{"sample":{}}', '{"sample":{"multipleInstances":false}}')) {
        Set-Content -LiteralPath "$configDirectory\config.json" -Value $json -Encoding ascii
        Assert (-not (Config-Value 'MultipleInstances')) 'Config section/default resolution'
    }
    foreach ($json in @('{invalid', '[]', '{"sample":null}', '{"sample":{"multipleInstances":"true"}}', '{"sample":{"exitTimeout":0}}', '{"sample":{"exitTimeout":-1}}', '{"sample":{"exitTimeout":1.5}}', '{"sample":{"exitTimeout":"5000"}}', '{"sample":{"exitTimeout":2147483648}}')) {
        Set-Content -LiteralPath "$configDirectory\config.json" -Value $json -Encoding ascii
        $rejected = $false
        try { $null = $configMethod.Invoke($null, [object[]]@([string]$configDirectory, 'sample')) } catch { $rejected = $true }
        Assert $rejected 'Invalid configuration was accepted'
    }
    Set-Content -LiteralPath "$configDirectory\config.json" -Value '{"sample":{"exitTimeout":1200}}' -Encoding ascii
    Assert ((Config-Value 'ExitTimeout') -eq 1200) 'Configured exitTimeout'
    Write-Output 'PASS: configuration defaults, section selection, exitTimeout, and invalid values'
    }
    $configTestFile = Join-Path $testRoot 'config-test.ps1'
    Set-Content -LiteralPath $configTestFile -Value $configTest.ToString() -Encoding utf8
    # Use the same .NET Framework runtime as the launcher for reflection tests.
    & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -File $configTestFile $PSScriptRoot $testRoot
    Assert ($LASTEXITCODE -eq 0) 'Configuration tests failed'
    $visibilityTest = Join-Path $testRoot 'VerifyVisibility.exe'
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /reference:System.Windows.Forms.dll /out:$visibilityTest "$PSScriptRoot\VerifyVisibility.cs"
    Assert ($LASTEXITCODE -eq 0) 'Visibility test compilation failed'
    & $visibilityTest "$PSScriptRoot\micro-launcher.exe" $nodeBinary "$testRoot\visibility"
    Assert ($LASTEXITCODE -eq 0) 'Visibility tests failed'
    $exitTest = Join-Path $testRoot 'VerifyExit.exe'
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /reference:System.Windows.Forms.dll /out:$exitTest "$PSScriptRoot\VerifyExit.cs"
    Assert ($LASTEXITCODE -eq 0) 'Exit test compilation failed'
    & $exitTest "$PSScriptRoot\micro-launcher.exe" $nodeBinary "$testRoot\exit" "$PSScriptRoot\test-exit.js" "$PSScriptRoot\examples\control.js"
    Assert ($LASTEXITCODE -eq 0) 'Exit protocol tests failed'
    $alertTest = Join-Path $testRoot 'VerifyAlert.exe'
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /reference:System.Windows.Forms.dll /out:$alertTest "$PSScriptRoot\VerifyAlert.cs"
    Assert ($LASTEXITCODE -eq 0) 'Alert test compilation failed'
    & $alertTest "$PSScriptRoot\micro-launcher.exe" $nodeBinary "$testRoot\alerts" "$PSScriptRoot\test-alert.js" "$PSScriptRoot\examples\control.js"
    Assert ($LASTEXITCODE -eq 0) 'Alert protocol tests failed'
    foreach ($mode in 'graceful', 'forced') {
        $case = Join-Path $testRoot "restart-$mode"
        New-Item -ItemType Directory -Path $case | Out-Null
        Copy-Item "$PSScriptRoot\micro-launcher.exe" "$case\demo.exe"
        Copy-Item "$PSScriptRoot\examples\control.js" $case
        Set-Content "$case\config.json" '{"demo":{"exitTimeout":1000}}'
        Set-Content "$case\demo_init.js" @'
const fs = require('fs');
const control = require('./control');
const state = { pid: process.pid, parent: process.ppid, args: process.argv.slice(2), path: process.env.PATH };
if (fs.existsSync('before.json')) {
    fs.writeFileSync('after.json', JSON.stringify(state));
} else {
    state.child = require('child_process').spawn(process.execPath, ['-e', 'setInterval(()=>{},1000)'], {windowsHide:true}).pid;
    fs.writeFileSync('before.json', JSON.stringify(state));
    control.on('exitRequested', () => {
        control.extendExitTimeout();
        if (state.args[0] === 'graceful') setTimeout(() => process.exit(0), 200);
    });
    control.restart().then(ok => fs.writeFileSync('accepted.json', JSON.stringify(ok)));
}
'@
        $p = Start-Process "$case\demo.exe" -ArgumentList $mode, '"argument with spaces"', '"quote\"inside"' -WindowStyle Hidden -PassThru
        $launched.Add($p)
        $before = Wait-Result "$case\before.json"
        $after = Wait-Result "$case\after.json"
        Assert (Wait-Result "$case\accepted.json") 'Restart was not acknowledged'
        Assert ($p.WaitForExit(5000) -and $after.parent -ne $before.parent -and $after.pid -ne $before.pid) 'Restart did not replace both processes'
        Assert ($before.path -ceq $after.path -and ($after.args -join '|') -ceq "$mode|argument with spaces|quote`"inside") 'Restart changed environment or arguments'
        Assert (!(Get-Process -Id $before.child -ErrorAction SilentlyContinue)) 'Orphan after restart'
        Write-Output "Restart ($mode) passed"
    }
    Write-Output "Test artifacts: $testRoot"
}
finally {
    $env:PATH = $originalPath
    foreach ($name in $savedNodeEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $savedNodeEnvironment[$name])
    }
    foreach ($p in $launched) {
        try { if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(5000) | Out-Null } } catch { }
        $p.Dispose()
    }
}
