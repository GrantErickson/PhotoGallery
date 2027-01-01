# Installs or updates Photo Gallery for all your computers, in your OneDrive (OneDrive\Apps\Photo Gallery):
#
#   app\                the app: a Release build with .NET included, so a computer needs nothing installed
#   release.txt         the list of its files, written last
#   Photo Gallery.exe   the launcher. On each computer it copies the app to %LOCALAPPDATA%\Programs\PhotoGallery when
#                       the folder has a newer one, keeps Photo Gallery in the Start menu, and starts it.
#
# On another computer, once OneDrive has the folder, double-click Photo Gallery.exe there once; after that Photo Gallery
# is in the Start menu, and each start picks up what was installed here since. The app never runs from OneDrive
# itself, so an update can't swap files under a copy that's open on another computer.
#
# The installed copy uses the same library data (%LOCALAPPDATA%\PhotoGallery) as the copy being worked on
# (PhotoGallery.bat, a Debug build titled "(dev)"). Both can be open at once: the first one opened does the background
# work, and the other takes over when it closes.
#
#   PhotoGallery.bat install
#   tools\Install.ps1 -Folder <folder> [-NoStart]    somewhere other than OneDrive\Apps\Photo Gallery; or without starting it

param([string]$Folder, [switch]$NoStart)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$project = Join-Path $repo 'src\PhotoGallery.App\PhotoGallery.App.csproj'
$launcherProject = Join-Path $repo 'src\PhotoGallery.Launcher\PhotoGallery.Launcher.csproj'
$build = Join-Path $repo 'src\PhotoGallery.App\bin\Release\net10.0-windows10.0.26100.0\win-x64'
$launcherBuild = Join-Path $repo 'src\PhotoGallery.Launcher\bin\Release\net48'
$local = Join-Path $env:LOCALAPPDATA 'Programs\PhotoGallery\PhotoGallery.exe'

if (-not $Folder) {
    $oneDrive = if ($env:OneDriveConsumer) { $env:OneDriveConsumer } else { $env:OneDrive }
    if (-not $oneDrive) {
        Write-Host 'OneDrive isn''t set up on this computer. Give the folder to install to: tools\Install.ps1 -Folder <folder>'
        exit 1
    }
    $Folder = Join-Path $oneDrive 'Apps\Photo Gallery'
}
$app = Join-Path $Folder 'app'
$list = Join-Path $Folder 'release.txt'

# This computer's copy is updated as it starts, which can't happen while it's open.
if (-not $NoStart -and (Get-Process PhotoGallery -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $local })) {
    Write-Host 'Photo Gallery is open. Close it, then run this again.'
    exit 1
}

Write-Host 'Building Photo Gallery (Release, with .NET included)...'
dotnet build $project -c Release -r win-x64 --self-contained -nologo -v q
if ($LASTEXITCODE -ne 0) { Write-Host 'The build failed; see the errors above.'; exit 1 }
dotnet build $launcherProject -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { Write-Host 'The launcher''s build failed; see the errors above.'; exit 1 }

# Which build it is: when, from which commit, and whether the working tree had changes on top.
$commit = git -C $repo rev-parse --short HEAD
$dirty = if (git -C $repo status --porcelain) { ', with changes not committed' } else { '' }
$name = "$(Get-Date -Format 'yyyy-MM-dd HH:mm') ($commit$dirty)"

Write-Host "Copying it to $Folder..."
New-Item -ItemType Directory -Force $app | Out-Null
# The list goes first, so no computer takes the folder for a complete release while it changes (they start the copy
# they have meanwhile).
if (Test-Path $list) { Remove-Item $list -Force }
robocopy $build $app /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { Write-Host "Copying failed (robocopy exit code $LASTEXITCODE)."; exit 1 }
foreach ($file in 'Photo Gallery.exe', 'Photo Gallery.exe.config') {
    Copy-Item -LiteralPath (Join-Path $launcherBuild $file) -Destination (Join-Path $Folder $file) -Force
}
[IO.File]::WriteAllText((Join-Path $Folder 'READ ME.txt'), @'
Photo Gallery
=============
Double-click "Photo Gallery.exe" to start Photo Gallery on this computer. The first time, it copies the app to this
computer (about 650 MB, which OneDrive may have to download first) and adds Photo Gallery to the Start menu. After
that, start it from the Start menu.

When a newer Photo Gallery is put here (PhotoGallery.bat install, on the computer it's built on), each computer picks
it up the next time it starts Photo Gallery. One that has Photo Gallery open says so in its status bar, with Restart
now, once OneDrive has brought all of it.

  app\                 the app
  release.txt          the list of its files
  Photo Gallery.exe    starts it, after updating this computer's copy
  (The library shared between your computers isn't here: it's in the "Photo Gallery Database" folder in your
  photo folder, with the photos.)

Each computer runs its own copy, in %LOCALAPPDATA%\Programs\PhotoGallery, and keeps its library data in
%LOCALAPPDATA%\PhotoGallery. Installing a newer one only replaces app\ and the files beside it.
'@)

$lines = New-Object 'System.Collections.Generic.List[string]'
$lines.Add("Photo Gallery $name")
foreach ($file in Get-ChildItem -LiteralPath $app -Recurse -File) {
    $lines.Add(('{0}{1}{2}{1}{3}' -f $file.Length, "`t", $file.LastWriteTimeUtc.Ticks, $file.FullName.Substring($app.Length + 1)))
}
[IO.File]::WriteAllLines("$list.partial", $lines)
Move-Item -LiteralPath "$list.partial" -Destination $list -Force

Write-Host "Installed Photo Gallery $name in $Folder."
if ($NoStart) { exit 0 }
Write-Host 'Starting it (this computer''s copy is updated first)...'
Start-Process -FilePath (Join-Path $Folder 'Photo Gallery.exe')
exit 0
