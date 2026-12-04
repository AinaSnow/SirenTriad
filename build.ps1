param([string]$HooksDevPath = (Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'))
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build SirenTriad.csproj -c Release "-p:HooksDevPath=$HooksDevPath" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    dotnet run --project Tests/SirenTriad.Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    New-Item -ItemType Directory -Path dist -Force | Out-Null
    $manifest = Get-Content SirenTriad.json -Raw -Encoding UTF8 | ConvertFrom-Json
    $version = [System.Reflection.AssemblyName]::GetAssemblyName((Join-Path $PSScriptRoot 'bin/Release/SirenTriad.dll')).Version.ToString()
    if ($version -ne $manifest.AssemblyVersion) { throw 'DLL and manifest versions differ' }
    Compress-Archive -LiteralPath @('bin/Release/SirenTriad.dll', 'bin/Release/SirenTriad.json', 'README.md', 'ANALYSIS.md', 'VERIFICATION.md', 'REFERENCES.md', 'THIRD-PARTY-NOTICES.txt') -DestinationPath "dist/SirenTriad-$version.zip" -Force
    Get-FileHash "dist/SirenTriad-$version.zip" -Algorithm SHA256
}
finally { Pop-Location }
