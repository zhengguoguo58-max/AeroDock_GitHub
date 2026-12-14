param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist\AeroDock'

if (Test-Path -LiteralPath $dist) {
    Remove-Item -LiteralPath $dist -Recurse -Force
}

$commonProps = @(
    '-c', 'Release',
    '-p:PublishSingleFile=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:SatelliteResourceLanguages=zh-Hans'
)

if ($FrameworkDependent) {
    Write-Host 'Publishing lightweight single-file AeroDock (requires .NET 8 Desktop Runtime)...'
    dotnet publish "$root\GlassDock.csproj" @commonProps -r win-x64 --self-contained false -o $dist
} else {
    Write-Host 'Publishing zero-dependency self-contained single-file AeroDock (win-x64)...'
    dotnet publish "$root\GlassDock.csproj" @commonProps -r win-x64 --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -o $dist
}

if ($LASTEXITCODE -ne 0) { throw 'AeroDock publish failed' }

$exeSize = [math]::Round((Get-Item (Join-Path $dist 'AeroDock.exe')).Length / 1MB, 1)
Write-Host ("Publish complete: {0} | AeroDock.exe={1} MB" -f $dist, $exeSize)
