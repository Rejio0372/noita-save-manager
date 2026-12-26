# Build tools\NoitaWorldTool.dll using the built-in Windows .NET Framework 4.0 C# compiler.
$ErrorActionPreference = "Stop"
$toolsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csPath = Join-Path $toolsDir "NoitaWorldTool.cs"
$dllPath = Join-Path $toolsDir "NoitaWorldTool.dll"

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path $csc)) {
    throw "Could not locate .NET Framework 4.0 csc.exe."
}

& $csc /nologo /target:library /optimize+ /out:$dllPath `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Xml.dll `
    $csPath

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}
Write-Host "Built: $dllPath"
