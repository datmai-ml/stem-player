# Builds dist\Stem-Player-Setup.exe. Needs only Windows: it uses the C# compiler that comes with it.
$ErrorActionPreference = 'Stop'
$dist = "$PSScriptRoot\dist"
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
New-Item -ItemType Directory -Force $dist | Out-Null

& $csc /nologo /target:winexe /r:System.Windows.Forms.dll "/win32icon:$PSScriptRoot\icon.ico" "/out:$dist\Stem Player.exe" "$PSScriptRoot\launcher.cs"
if ($LASTEXITCODE) { throw 'Building the launcher failed.' }

$embedded = 'main.py', 'server.py', 'youtube.py', 'sample.py', 'roformer.py', 'index.html', 'player-worklet.js', 'icon.ico', 'requirements.txt' |
    ForEach-Object { "/resource:$PSScriptRoot\$_,$_" }
& $csc /nologo /optimize /platform:x64 /target:winexe `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll `
    "/win32icon:$PSScriptRoot\icon.ico" "/win32manifest:$PSScriptRoot\installer.manifest" `
    $embedded "/resource:$dist\Stem Player.exe,Stem Player.exe" `
    "/out:$dist\Stem-Player-Setup.exe" "$PSScriptRoot\installer.cs"
if ($LASTEXITCODE) { throw 'Building the installer failed.' }
Remove-Item "$dist\Stem Player.exe"
"Built $dist\Stem-Player-Setup.exe"
