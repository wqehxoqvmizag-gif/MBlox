#requires -Version 5.1
[CmdletBinding()]
param([switch]$LocalOnly)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Для сборки установщика нужна Windows x64.' }
$repo = Split-Path -Parent $PSScriptRoot
$github = 'wqehxoqvmizag-gif/MBlox'
$version = ([xml](Get-Content "$repo\Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Нужна версия X.Y.Z.' }
$tag = "v$version"
$notes = "$repo\installer\$tag.md"
$out = "$repo\artifacts\$tag"
$files = @('MB-Setup-win-x64.exe', 'MB-Setup-win-x64.exe.sig', 'MB-win-x64.zip')

function Find-ReleaseTool([string]$name, [string[]]$paths) {
    $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    foreach ($file in @($command.Source) + $paths) {
        if (!$file -or !(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
        if ($name -eq 'dotnet.exe' -and !(& $file --list-sdks | Where-Object { $_ -match '^10\.' })) { continue }
        if ($name -eq 'ISCC.exe' -and !(Test-Path "$(Split-Path $file)\Languages\Russian.isl")) { continue }
        return $file
    }
}

function Get-ReleaseTool([string]$name, [string[]]$paths, [string]$package) {
    $file = Find-ReleaseTool $name $paths
    if (!$file) {
        if ((Read-Host "Не найден $package. Установить через winget? [Y/N]") -ne 'Y') {
            throw "Для продолжения нужен $package."
        }
        & winget.exe install --id $package --exact --source winget
        if ($LASTEXITCODE -ne 0) { throw "Не удалось установить $package." }
        $file = Find-ReleaseTool $name $paths
        if (!$file) { throw "Проверьте установку $package и повторите запуск. Для Inno Setup нужен русский язык." }
    }
    return $file
}

$dotnet = Get-ReleaseTool 'dotnet.exe' @("$HOME\.dotnet\dotnet.exe","$env:ProgramFiles\dotnet\dotnet.exe") 'Microsoft.DotNet.SDK.10'
$paths = foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, "$env:LOCALAPPDATA\Programs")) {
    foreach ($major in 6,7) { "$base\Inno Setup $major\ISCC.exe" }
}
$compiler = Get-ReleaseTool 'ISCC.exe' $paths 'JRSoftware.InnoSetup'
$env:MB_RELEASE_DOTNET = $dotnet
$env:PATH = @((Split-Path $compiler), (Split-Path $dotnet), $env:PATH) -join [IO.Path]::PathSeparator

Write-Host "M|B $tag   1/4   Проверка обновлений на тестовых данных"
& $dotnet test "$repo\tests\MBlox.Tests" -c Release --filter 'FullyQualifiedName~UpdateTests' -m:1
if ($LASTEXITCODE -ne 0) { throw 'Тесты обновления не прошли.' }

Write-Host '2/4   Подготовка ключа издателя'
& $dotnet run --project "$repo\tools\MBlox.Release" -c Release -- prepare $repo
if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить ключ издателя.' }

Write-Host '3/4   Проверка Inno Setup на временной установке'
& "$repo\tests\Test-InstallerUpdate.ps1"

Write-Host '4/4   Сборка и подпись'
. "$PSScriptRoot\Copy-MBProject.ps1"
$work = Join-Path ([IO.Path]::GetTempPath()) ('MB-release-' + [Guid]::NewGuid().ToString('N'))
try {
    Copy-MBProject $repo $work
    & "$work\Update-MBlox.ps1" -Release
    foreach ($file in $files) {
        if ((Get-Item -LiteralPath "$work\$file").Length -le 0) { throw "Пустой файл $file." }
    }
    if (Test-Path -LiteralPath $out) { $out += '-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') }
    New-Item -ItemType Directory -Path $out | Out-Null
    foreach ($file in $files) { Copy-Item -LiteralPath "$work\$file" -Destination $out }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
Write-Host "Готово. Файлы выпуска сохранены в $out" -ForegroundColor Green
if ($LocalOnly) { return }
Start-Process explorer.exe -ArgumentList ('"{0}"' -f $out)
if (!(Test-Path -LiteralPath $notes)) {
    $notes = Join-Path $out "$tag.md"
    Read-Host "Что изменилось в $tag" | Set-Content -LiteralPath $notes -Encoding UTF8
}
Write-Host "Публичный выпуск $github $tag"
Get-Content -LiteralPath $notes -Encoding UTF8 | Write-Host
$files | Write-Host
Write-Host 'Исходники не отправляются. Если тега нет, GitHub создаст его на текущей основной ветке GitHub.'
if ((Read-Host 'Опубликовать эти файлы как последнюю стабильную версию? [Y/N]') -ne 'Y') { return }

$gh = Get-ReleaseTool 'gh.exe' @("$env:ProgramFiles\GitHub CLI\gh.exe","$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe") 'GitHub.cli'
& $gh auth status --hostname github.com
if ($LASTEXITCODE -ne 0) {
    & $gh auth login --hostname github.com --web --git-protocol https
    if ($LASTEXITCODE -ne 0) { throw 'Вход в GitHub не завершён.' }
}
$latest = & $gh api "repos/$github/releases/latest" --jq '.tag_name'
if ($LASTEXITCODE -ne 0 -or $latest -notmatch '^[vV]?(\d+\.\d+\.\d+)$') { throw 'Не удалось проверить последнюю версию.' }
if ([version]$Matches[1] -ge [version]$version) { throw "На GitHub уже есть $latest. Публикация остановлена." }
$assets = foreach ($file in $files) { Join-Path $out $file }
& $gh release create $tag @assets --repo $github --title "M|B $tag" --notes-file $notes --latest
if ($LASTEXITCODE -ne 0) { throw 'Проверьте страницу Releases и черновики GitHub. Локальные файлы сохранены.' }
& $gh release view $tag --repo $github --web
