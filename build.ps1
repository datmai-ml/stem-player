# Builds the app folder. Needs uv and ffmpeg. Run again after changing the source files.
param([string]$Out = "$HOME\Stem Player")
$ErrorActionPreference = 'Stop'
$app = "$Out\app"
New-Item -ItemType Directory -Force "$app\models" | Out-Null

if (-not (Test-Path "$app\python\pythonw.exe")) {
    uv python install 3.12
    $base = uv python find --managed-python 3.12
    Copy-Item -Recurse (Split-Path $base) "$app\python"
    uv pip install --python "$app\python\python.exe" --break-system-packages --link-mode copy --index-strategy unsafe-best-match -r "$PSScriptRoot\requirements.txt"
    if ($LASTEXITCODE) { throw 'Installing the libraries failed.' }
}
if (-not (Test-Path "$app\ffmpeg.exe")) {
    $ffmpeg = "$env:ProgramData\chocolatey\lib\ffmpeg\tools\ffmpeg\bin\ffmpeg.exe"
    if (-not (Test-Path $ffmpeg)) { $ffmpeg = (Get-Command ffmpeg).Source }
    Copy-Item $ffmpeg "$app\ffmpeg.exe"
}
$model = "$app\models\BS-Rofo-SW-Fixed.ckpt"
if (-not (Test-Path $model)) {
    'Downloading the BS-RoFormer SW model (700 MB)...'
    curl.exe -L --fail -o "$model.part" https://huggingface.co/FractalSurfer/BS-RoFormer-SW-6stem/resolve/main/BS-Rofo-SW-Fixed.ckpt
    if ($LASTEXITCODE) { throw 'Downloading the model failed.' }
    if ((Get-FileHash "$model.part").Hash -ne '24E7D35EE9C64415673D3FD33E06A67CAC2C103C5DF6267BA1576459C775916E') {
        throw 'The downloaded model is damaged or has changed.'
    }
    Move-Item "$model.part" $model
}
foreach ($file in 'main.py', 'server.py', 'roformer.py', 'index.html', 'player-worklet.js', 'icon.ico') {
    Copy-Item -Force "$PSScriptRoot\$file" $app
}
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /r:System.Windows.Forms.dll "/win32icon:$PSScriptRoot\icon.ico" "/out:$Out\Stem Player.exe" "$PSScriptRoot\launcher.cs"
if ($LASTEXITCODE) { throw 'Building the exe failed.' }
"Built $Out\Stem Player.exe"
