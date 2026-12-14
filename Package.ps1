$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    $output = Join-Path $PSScriptRoot "artifacts\WorkspaceSteward-0.2.0-win-x64"
    if (Test-Path -LiteralPath $output) { throw "Move the previous package folder before packaging." }
    dotnet build WorkspaceSteward.slnx -c Release -m:1
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    dotnet run --project Checks -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Checks failed" }
    dotnet publish Desktop -c Release -r win-x64 --self-contained true -p:DebugType=None -o $output
    if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed" }
    dotnet publish Cli -c Release -r win-x64 --self-contained true -p:DebugType=None -o "$output\cli"
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed" }
    Copy-Item -LiteralPath README.md -Destination $output
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($output, "$output.zip")
} finally {
    Pop-Location
}
