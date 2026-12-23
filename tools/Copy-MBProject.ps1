# Stage only build inputs, never the active installation or release credentials.
function Copy-MBProject([string]$repo, [string]$work) {
    New-Item -ItemType Directory -Path "$work\installer" -Force | Out-Null
    Copy-Item "$repo\Update-MBlox.ps1" $work
    Copy-Item "$repo\Directory.Build.props" $work
    Copy-Item "$repo\installer\MB.iss" "$work\installer"
    if (Test-Path "$repo\installer\MB-update.pub") {
        Copy-Item "$repo\installer\MB-update.pub" "$work\installer"
    }
    foreach ($project in 'src\MBlox.Core', 'src\MBlox.Desktop', 'tools\MBlox.Release') {
        $base = "$repo\$project"
        foreach ($file in Get-ChildItem -LiteralPath $base -File -Recurse | Where-Object {
            $_.FullName.Substring($base.Length) -notmatch '[\\/](bin|obj|artifacts)[\\/]' -and
            $_.Extension -in '.cs','.csproj','.xaml','.html','.css','.js','.json','.ico','.png','.svg','.manifest'
        }) {
            $dest = Join-Path $work $file.FullName.Substring($repo.Length + 1)
            New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $dest
        }
    }
}
