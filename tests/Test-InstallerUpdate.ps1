# Run in Windows PowerShell or pwsh with .NET 10 and Inno Setup 6.3+ on PATH.
# Compile the production recipe with a unique test AppId and sandboxed shortcuts.
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'This integration test requires Windows.' }
$compiler = (Get-Command ISCC.exe).Source
$repo = Split-Path -Parent $PSScriptRoot
$id = [Guid]::NewGuid().ToString('D').ToUpperInvariant()
$root = Join-Path ([IO.Path]::GetTempPath()) "MB-test-$id"
$work = Join-Path $root 'build'
$target = Join-Path $root 'Programs\M B'
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$id}_is1"
$setup = Join-Path $work 'MB-Setup-win-x64.exe'
$exe = Join-Path $target 'MBlox.exe'
$uninstall = Join-Path $target 'unins000.exe'
if ((Test-Path $root) -or (Test-Path $key)) { throw 'Test directory or AppId in use.' }

function Invoke-TestSetup([string]$Directory, [switch]$Update, [switch]$MustFail) {
    $options = @('/VERYSILENT','/NORESTART','/SUPPRESSMSGBOXES','/SP-',('/DIR="{0}"' -f $Directory))
    if ($Update) { $options += '/MBUPDATE=1' }
    $process = Start-Process -FilePath $setup -ArgumentList $options -Wait -PassThru
    if (($process.ExitCode -ne 0) -ne [bool]$MustFail) { throw "Unexpected Setup exit code $($process.ExitCode)" }
}

try {
    . "$repo\tools\Copy-MBProject.ps1"
    Copy-MBProject $repo $work
    $recipe = Get-Content "$repo\installer\MB.iss" -Raw -Encoding UTF8
    $production = '00B175B8-40DA-43AF-835F-C0D83848AB08'
    $recipe = $recipe.Replace($production,$id).Replace('{userdesktop}', '{app}\Desktop').Replace('{userprograms}', '{app}\Menu')
    $recipe = $recipe.Replace('{localappdata}\Programs\MB', $target)
    if (!$recipe.Contains("AppId={{$id}") -or $recipe.Contains($production) -or
        !$recipe.Contains("DefaultDirName=$target") -or $recipe.Contains('{user')) { throw 'Test isolation failed.' }
    [IO.File]::WriteAllText("$work\installer\MB.iss", $recipe, [Text.UTF8Encoding]::new($true))
    $sentinels = foreach ($name in 'Portal\Sessions\user','Portal\history','Profiles\default','GameFlags\game','launcher.json','Backups\flags') {
        $path = Join-Path "$root\MBlox" $name
        New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
        [IO.File]::WriteAllText($path,$id)
        $path
    }

    $current = ([xml](Get-Content "$repo\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
    foreach ($version in '0.3.0', $current) {
        $props = [xml](Get-Content "$repo\Directory.Build.props" -Raw)
        $props.Project.PropertyGroup.Version = $version
        $props.Save("$work\Directory.Build.props")
        & "$work\Update-MBlox.ps1" -Package
        & $compiler /Q "$work\installer\MB.iss"
        if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
        if ($version -eq '0.3.0') {
            Invoke-TestSetup $target
        } else {
            Invoke-TestSetup "$root\wrong" -Update -MustFail
            if (Test-Path "$root\wrong\MBlox.exe") { throw 'Setup created a second copy.' }
            Invoke-TestSetup $target -Update
            Invoke-TestSetup $target -Update -MustFail
        }
        if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne "$version.0" -or
            (Get-ItemProperty $key).InstallLocation.TrimEnd('\') -ne $target -or
            @(Get-ChildItem "$root\Programs" -Recurse -Filter MBlox.exe).Count -ne 1 -or
            @(Get-ChildItem $target -Filter 'unins*.exe').Count -ne 1) { throw 'Unexpected installation state.' }
        foreach ($path in $sentinels) {
            if ([IO.File]::ReadAllText($path) -ne $id) { throw 'User data changed.' }
        }
    }
    Write-Output 'Temporary Inno Setup upgrade passed.'
} finally {
    if (Test-Path $uninstall) {
        $result = Start-Process $uninstall -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait -PassThru
        if ($result.ExitCode -ne 0) { throw "Test uninstall failed. See $root" }
    }
    if (Test-Path $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
