<#
.SYNOPSIS
  Builds the ClaudeBridge AutoCAD plugin, deploys it as a .bundle, installs the MCP server's
  Python dependencies and prints the MCP config entries for Claude Desktop and Claude Code.

.DESCRIPTION
  Needs no admin rights: the bundle goes to %APPDATA%\Autodesk\ApplicationPlugins (per user),
  and pip installs into the chosen Python. Close AutoCAD before deploying, because AutoCAD
  locks the plugin DLL while it runs.

.EXAMPLE
  .\install.ps1
  .\install.ps1 -Python C:\Python313\python.exe -SkipPip
#>
param(
    [string]$Python = "",
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [switch]$SkipPip
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$project = Join-Path $root "autocad_plugin\ClaudeBridge\ClaudeBridge.csproj"
$bundle = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\ClaudeBridge.bundle"
$serverScript = Join-Path $root "server\autocad_mcp_server.py"

function Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }

# ---------------------------------------------------------------- build
if (-not $SkipBuild) {
    Step "Building ClaudeBridge ($Configuration)"
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
    if (-not $dotnet -and (Test-Path "$env:ProgramFiles\dotnet\dotnet.exe")) { $dotnet = "$env:ProgramFiles\dotnet\dotnet.exe" }
    if (-not $dotnet) { throw "dotnet not found. Install the .NET 10 SDK: winget install Microsoft.DotNet.SDK.10" }
    $sdks = & $dotnet --list-sdks
    if (-not ($sdks | Where-Object { $_ -match '^(1[0-9])\.' })) { throw ".NET 10 SDK or newer required (found: $($sdks -join ', '))" }
    & $dotnet build $project -c $Configuration -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}
$out = Join-Path $root "autocad_plugin\ClaudeBridge\bin\$Configuration\net10.0-windows"

# --------------------------------------------------------------- deploy
Step "Deploying bundle to $bundle"
$deployedDll = Join-Path $bundle "Contents\ClaudeBridge.dll"
if (Test-Path $deployedDll) {
    try { [IO.File]::Open($deployedDll, 'Open', 'ReadWrite', 'None').Dispose() }
    catch { throw "AutoCAD has the plugin DLL loaded. Close AutoCAD and run this script again." }
}
$contents = Join-Path $bundle "Contents"
New-Item -ItemType Directory -Force $contents | Out-Null
Copy-Item (Join-Path $out "PackageContents.xml") $bundle -Force
# Only our own assembly and the one Roslyn assembly AutoCAD does not ship. The other
# Microsoft.CodeAnalysis*.dll (4.10) are loaded from the AutoCAD 2027 folder.
foreach ($f in "ClaudeBridge.dll", "ClaudeBridge.pdb", "Microsoft.CodeAnalysis.CSharp.Scripting.dll") {
    Copy-Item (Join-Path $out $f) $contents -Force
}
Get-ChildItem $bundle -Recurse -File | ForEach-Object { "    " + $_.FullName.Substring($bundle.Length + 1) }

# ------------------------------------------------------------ MCP server
if (-not $Python) {
    $Python = (Get-Command python -ErrorAction SilentlyContinue).Source
    if (-not $Python) { throw "Python not found on PATH. Pass -Python C:\path\to\python.exe (3.10+)." }
}
if (-not $SkipPip) {
    Step "Installing MCP server dependencies with $Python"
    & $Python -m pip install --disable-pip-version-check -q -r (Join-Path $root "server\requirements.txt")
    if ($LASTEXITCODE -ne 0) { throw "pip install failed" }
}

# --------------------------------------------------------------- config
$entry = [ordered]@{ autocad = [ordered]@{ command = $Python; args = @($serverScript) } }
Step "Claude Desktop: add this to mcpServers in $env:APPDATA\Claude\claude_desktop_config.json"
([ordered]@{ mcpServers = $entry } | ConvertTo-Json -Depth 5)
Step "Claude Code: run"
"claude mcp add autocad --scope user -- `"$Python`" `"$serverScript`""
Write-Host ""
Write-Host "Start AutoCAD 2027; the command line shows '[Claude bridge] listening on 127.0.0.1:53003'." -ForegroundColor Green
