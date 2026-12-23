[CmdletBinding()]
param([switch]$Package, [switch]$Release, [switch]$InitSigningKey, [switch]$BackupSigningKey)

$ErrorActionPreference = 'Stop'
$publisher = Join-Path $PSScriptRoot 'tools\MBlox.Release'
$project = Join-Path $PSScriptRoot 'src\MBlox.Desktop\MBlox.Desktop.csproj'
$target = Join-Path $PSScriptRoot 'artifacts\MBlox-Hybrid'
$exe = Join-Path $target 'MBlox.exe'
$dotnet = $env:MB_RELEASE_DOTNET
if (!$dotnet) {
    $dotnet = Join-Path $HOME '.dotnet\dotnet.exe'
    if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet.exe).Source }
}
if ($BackupSigningKey) {
    & $dotnet run --project $publisher -c Release -- backup $PSScriptRoot
    if ($LASTEXITCODE -ne 0) { throw 'Signing key backup failed.' }
    return
}
if ($InitSigningKey) {
    & $dotnet run --project $publisher -c Release -- init $PSScriptRoot
    if ($LASTEXITCODE -ne 0) { throw 'Signing key initialization failed.' }
    return
}
if ($Release) {
    if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'installer\MB-update.pub'))) {
        throw 'Missing update key. Restore MB-update.pub or run -InitSigningKey once for the very first release.'
    }
    $compiler = (Get-Command ISCC.exe).Source
    $Package = $true
}
$buildOptions = @($project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:SatelliteResourceLanguages=ru', '-p:DebugType=None', '-m:1')
$manifest = Join-Path $PSScriptRoot 'installer\MB-publish.tmp'
if ($Package) { $buildOptions += "-p:MBPackageManifest=$manifest" }

# Finish compilation before asking the existing window to close.
& $dotnet build @buildOptions --no-incremental -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Build failed. Installation unchanged.' }

foreach ($path in @((Split-Path $target), $target)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Installation directory must not be a junction or symbolic link.'
    }
}
if (!(Test-Path -LiteralPath $target)) {
    New-Item -ItemType Directory -Path $target | Out-Null
}
$files = @(Get-ChildItem -LiteralPath $target -Recurse -Force)
if ($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) {
    throw 'Unexpected link inside installation directory.'
}

$running = @(Get-Process -Name MBlox -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
foreach ($app in $running) {
    if (!$app.CloseMainWindow() -or !$app.WaitForExit(15000)) {
        throw 'MBlox is busy. Finish editing, close the window and retry. Installation unchanged.'
    }
}

# Check all files before MSBuild can copy even one part of the portal.
foreach ($file in $files) {
    if (!$file.PSIsContainer) {
        $handle = [IO.File]::Open($file.FullName, 'Open', 'ReadWrite', 'None')
        $handle.Dispose()
    }
}

# Keep one transient rollback archive in memory. Never stage a second installation.
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$stream = [IO.MemoryStream]::new()
try {
    $archive = [IO.Compression.ZipArchive]::new($stream, 'Create', $true)
    try {
        foreach ($file in $files) {
            if ($file.PSIsContainer) { continue }
            $name = $file.FullName.Substring($target.Length + 1)
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Fastest') | Out-Null
        }
    } finally { $archive.Dispose() }

    try {
        if ($Package -and (Test-Path -LiteralPath $manifest)) { Remove-Item -LiteralPath $manifest }
        & $dotnet publish @buildOptions --no-build --no-restore -o $target
        if ($LASTEXITCODE -ne 0) { throw 'Publication failed.' }
        foreach ($name in 'MBlox.exe','MBlox.dll','Portal\index.html','Portal\portal.css','Portal\portal.js') {
            if (!(Test-Path -LiteralPath (Join-Path $target $name) -PathType Leaf)) { throw "Missing $name" }
        }
        $version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props'))).Project.PropertyGroup.Version
        if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne "$version.0") {
            throw 'Unexpected MBlox.exe version.'
        }
        Write-Output "Verified MBlox.exe $version"
        foreach ($asset in 'index.html','portal.css','portal.js') {
            $item = Get-Item -LiteralPath (Join-Path $PSScriptRoot ("src\MBlox.Desktop\Portal\" + $asset))
            $installed = Join-Path $target ('Portal\' + $item.Name)
            if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $item.FullName).Hash) {
                throw 'Portal files do not match this build.'
            }
        }
    } catch {
        $stream.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
        try {
            foreach ($entry in $archive.Entries) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $target $entry.FullName), $true)
            }
        } finally { $archive.Dispose() }
        throw
    }
} finally { $stream.Dispose() }
Write-Output "Updated $exe"
if ($running.Count -gt 0) { Start-Process -FilePath $exe -WindowStyle Hidden }

if ($Package) {
    # Package only this invocation's MSBuild outputs, never a wildcard over the installation.
    $zip = Join-Path $PSScriptRoot 'MB-win-x64.zip'
    $partial = $zip + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $include = Join-Path $PSScriptRoot 'installer\MB-files.iss'
    $entries = [Collections.Generic.List[string]]::new()
    $names = @(Get-Content -LiteralPath $manifest -Encoding UTF8 | ForEach-Object { $_.Replace('\','/') } | Sort-Object -Unique)
    foreach ($required in 'MBlox.exe','MBlox.dll','MBlox.Core.dll','MBlox.deps.json','MBlox.runtimeconfig.json','coreclr.dll','WebView2Loader.dll','Portal/index.html','Portal/portal.css','Portal/portal.js') {
        if ($required -notin $names) { throw "Cannot package without $required" }
    }
    try {
        $packageFile = [IO.File]::Open($partial, 'CreateNew', 'ReadWrite', 'None')
        try {
            $archive = [IO.Compression.ZipArchive]::new($packageFile, 'Create', $true)
            try {
                foreach ($name in $names) {
                    if ($name -match '\.(pdb|xml)$') { continue }
                    if ($name -notmatch '^(runtimes/win-x64/native/WebView2Loader\.dll|createdump\.exe|MBlox\.(exe|deps\.json|runtimeconfig\.json)|Portal/(index\.html|portal\.(js|css))|(?:ru/)?[\w.+-]+\.dll|[\w.-]+\.dat)$') {
                        throw "Unexpected publish output: $name"
                    }
                    $relative = $name.Replace('/','\')
                    $file = Join-Path $target $relative
                    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file, $name, 'Optimal') | Out-Null
                    $dir = Split-Path -Parent $relative
                    if ($dir) { $dir = '\' + $dir }
                    $entries.Add(('Source: "..\artifacts\MBlox-Hybrid\{0}"; DestDir: "{{app}}{1}"; Flags: ignoreversion' -f $relative,$dir))
                }
            } finally { $archive.Dispose() }
        } finally { $packageFile.Dispose() }
        $entries | Set-Content -LiteralPath $include -Encoding UTF8
        Move-Item -LiteralPath $partial -Destination $zip -Force
        Write-Output "Packaged $($entries.Count) files in $zip"
    } finally {
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
        Remove-Item -LiteralPath $manifest -ErrorAction SilentlyContinue
    }
}

if ($Release) {
    $signature = Join-Path $PSScriptRoot 'MB-Setup-win-x64.exe.sig'
    if (Test-Path -LiteralPath $signature) { Remove-Item -LiteralPath $signature }
    & $compiler (Join-Path $PSScriptRoot 'installer\MB.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Setup build failed.' }
    & $dotnet run --project $publisher -c Release -- sign $PSScriptRoot
    if ($LASTEXITCODE -ne 0) { throw 'Signing failed. Do not publish this release.' }
}
