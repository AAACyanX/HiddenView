[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$Output = ''
)

# Framework-dependent publish: small output (~200 KB), requires .NET 10 Desktop Runtime
# on the target machine. For a self-contained single-file build use publish.bat / publish.sh.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($Output)) { $Output = Join-Path $here 'publish-fd' }
$project = Join-Path $here 'ImgZip.csproj'

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

if (Test-Path $Output) { Remove-Item -LiteralPath $Output -Recurse -Force }
New-Item -ItemType Directory -Path $Output -Force | Out-Null

dotnet publish $project -c $Configuration -r $Runtime --self-contained false `
    -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o $Output
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Remove-Item -LiteralPath (Join-Path $Output 'HiddenView.pdb') -ErrorAction SilentlyContinue

$exe = Join-Path $Output 'HiddenView.exe'
$size = [math]::Round((Get-Item -LiteralPath $exe).Length / 1KB, 1)
$hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
Write-Host ("Done: " + $exe)
Write-Host ("EXE SHA256: " + $hash)
Write-Host ("EXE Size: " + $size + " KB (requires .NET 10 Desktop Runtime)")
