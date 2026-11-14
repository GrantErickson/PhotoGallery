# Installs or updates the copy of Photo Gallery used day to day: a Release build in %LOCALAPPDATA%\Programs\PhotoGallery
# with a Start menu shortcut (right-click it > Pin to taskbar, once). It uses the same library data
# (%LOCALAPPDATA%\PhotoGallery) as the copy being worked on (PhotoGallery.bat, a Debug build titled "(dev)"). Both can
# be open at once: the first one opened does the background work, and the other takes over when it closes.
#
#   PhotoGallery.bat install

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src\PhotoGallery.App\PhotoGallery.App.csproj'
$build = Join-Path $repo 'src\PhotoGallery.App\bin\Release\net10.0-windows10.0.26100.0\win-x64'
$target = Join-Path $env:LOCALAPPDATA 'Programs\PhotoGallery'
$exe = Join-Path $target 'PhotoGallery.exe'

# Its files can't be replaced while it runs.
if (Get-Process PhotoGallery -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    Write-Host 'The installed Photo Gallery is open. Close it, then run this again.'
    exit 1
}

Write-Host 'Building Photo Gallery (Release)...'
dotnet build $project -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) {
    Write-Host 'The build failed; see the errors above.'
    exit 1
}

Write-Host "Copying it to $target..."
robocopy $build $target /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) {
    Write-Host "Copying failed (robocopy exit code $LASTEXITCODE)."
    exit 1
}

$link = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'Photo Gallery.lnk'))
$link.TargetPath = $exe
$link.WorkingDirectory = $target
$link.Description = 'Photo Gallery'
$link.Save()

Write-Host 'Installed. It is in the Start menu as Photo Gallery (right-click it > Pin to taskbar, the first time).'
Start-Process $exe
exit 0
