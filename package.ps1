# Builds the portable editor and CLI as separate self-contained payloads.
# Output: STB Editor\ (folder) and STBEditor-<version>.zip in dist\ or -OutputRoot.
param(
    [string]$Version,
    [string]$OutputRoot
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if (!$Version) {
    $Version = ([xml](Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Raw)).Project.PropertyGroup.Version
}
$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "C:\Program Files\dotnet\dotnet.exe" }
$isolated = [bool]$OutputRoot
$dist = if ($isolated) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
} else {
    Join-Path $root "dist"
}
$stage = Join-Path $dist "STB Editor"
$payload = Join-Path $stage "app"
$cli = Join-Path $stage "cli"
$zip = Join-Path $dist "STBEditor-$Version.zip"

if ($isolated) {
    if ((Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $zip)) {
        throw "-OutputRoot already contains package outputs. Choose a fresh directory."
    }
} elseif (Test-Path -LiteralPath $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Force $payload | Out-Null
New-Item -ItemType Directory -Force (Join-Path $stage "fonts") | Out-Null

& $dotnet publish (Join-Path $root "src\Editor.App\Editor.App.csproj") -c Release -r win-x64 --self-contained true `
    -p:Version=$Version -p:DebugType=none -p:SatelliteResourceLanguages=en -p:PortableLayout=true -o $payload
if ($LASTEXITCODE -ne 0) { throw "editor publish failed" }
if (!(Test-Path -LiteralPath (Join-Path $stage "STBEditor.exe"))) { throw "portable apphost missing" }

& $dotnet publish (Join-Path $root "src\Editor.Cli\Editor.Cli.csproj") -c Release -r win-x64 --self-contained true `
    -p:Version=$Version -p:DebugType=none -p:SatelliteResourceLanguages=en -o $cli
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed" }
if (!(Test-Path -LiteralPath (Join-Path $cli "stbedit-cli.exe"))) { throw "portable CLI apphost missing" }
@"
STB Editor $Version

Extract to any folder, for example under the game folder: C:\Skyrim\STB Editor\
Run STBEditor.exe (no installation needed; .NET is included).
Keep app beside STBEditor.exe. The separate cli folder contains stbedit-cli.exe and its own .NET runtime.
Optional interface fonts: put your own .ttf or .otf files in fonts beside STBEditor.exe,
restart the editor, then choose a filename in View -> Settings -> Interface font.
Custom fonts use their own built-in style and weight. Code and logs stay monospace.
For updates, preserve fonts and replace the rest; do not merge old and new app or cli files.

With MO2: Executables (gears icon) -> + -> Add from file -> STBEditor.exe.
No arguments are required. The editor reads the MO2 profile and mod folders itself,
so launching through MO2 is optional; you can also run it directly.

If the editor is inside the game folder, it detects that game automatically.
Settings, cache and logs: %LOCALAPPDATA%\STBEditor (logs\editor.log).

From the extracted folder in PowerShell:
  .\cli\stbedit-cli.exe live --help
  .\cli\stbedit-cli.exe live sessions
  .\cli\stbedit-cli.exe live status
  .\cli\stbedit-cli.exe plugins C:\Skyrim

Live connects to the open editor. First enable inspection under View -> AI / MCP -> Local API
(Named Pipes); leave edits off unless needed. The separate HTTP MCP switch is optional and is
not required for Live. Only enable access for trusted local programs. If more than one session
matches, use --instance with the intended ID. Attach never starts an editor.
A timed-out request may still be running; check live job status with its job/request ID on
the same instance before taking another action. Never retry a save just because reload failed.
See https://github.com/STB-Team/STB-Editor for Live examples, save recovery and diagnostics.
"@ | Set-Content -Encoding utf8 (Join-Path $stage "README.txt")

if (!$isolated -and (Test-Path -LiteralPath $zip)) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -LiteralPath $stage -DestinationPath $zip -CompressionLevel Optimal
$size = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
"Packed $zip ($size MB)"
