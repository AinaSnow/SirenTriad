param(
    [string]$EnginePath = 'C:/Users/AinaSnow/Downloads/engine/TTC_Siren.exe',
    [string]$CardDatabase = 'C:/Users/AinaSnow/Downloads/engine/TTC_Siren_PYPY/data/幻卡数据库.csv',
    [int]$Port = 15001
)
$ErrorActionPreference = 'Stop'
$testDir = Join-Path $PSScriptRoot '../diagnostics'
New-Item -ItemType Directory -Path $testDir -Force | Out-Null
$rows = Import-Csv -LiteralPath $CardDatabase
function New-TestCard([int]$id, [int]$owner, [bool]$hidden = $false) {
    if ($id -eq 0) { return @{ Id=0; U=0; R=0; D=0; L=0; Owner=0; Present=$false; Usable=$false; Type=0; Rarity=0 } }
    if ($hidden) { return @{ Id=0; U=0; R=0; D=0; L=0; Owner=$owner; Present=$true; Usable=$true; Type=0; Rarity=0 } }
    $r = $rows | Where-Object { [int]$_.序号 -eq $id } | Select-Object -First 1
    return @{ Id=$id; U=[int]$r.Top; R=[int]$r.Right; D=[int]$r.Bottom; L=[int]$r.Left; Owner=$owner; Present=$true; Usable=$true; Type=0; Rarity=[int]$r.星级 }
}
$cases = @(
    @{ Name='NPC-basic'; Owner=1; PvP=$false; Rules=''; Hidden=$true },
    @{ Name='PvP-blue'; Owner=1; PvP=$true; Rules='全明牌'; Hidden=$false },
    @{ Name='PvP-red'; Owner=2; PvP=$true; Rules='全明牌'; Hidden=$false },
    @{ Name='NPC-same-plus'; Owner=1; PvP=$false; Rules='同数,加算'; Hidden=$true },
    @{ Name='PvP-reverse-ace'; Owner=2; PvP=$true; Rules='全明牌,逆转,王牌杀手'; Hidden=$false },
    @{ Name='NPC-order'; Owner=1; PvP=$false; Rules='秩序'; Hidden=$true }
)
$fixtures = foreach ($case in $cases) {
    $board = @(for ($i=0; $i -lt 8; $i++) { New-TestCard ($i+1) (1 + ($i % 2)) }) + @(New-TestCard 0 0)
    $mine = @(New-TestCard 9 $case.Owner) + @(1..4 | ForEach-Object { New-TestCard 0 0 })
    $opponent = @(New-TestCard 10 (3-$case.Owner) $case.Hidden) + @(1..4 | ForEach-Object { New-TestCard 0 0 })
    @{
        Session=1; MyOwner=$case.Owner; CurrentPlayer=$case.Owner; Phase=1; IsPlayerMatch=$case.PvP;
        Rules=$case.Rules; Blue=$(if ($case.Owner -eq 1) { $mine } else { $opponent });
        Red=$(if ($case.Owner -eq 2) { $mine } else { $opponent }); Board=$board;
        NpcIds=@(10,11,12,13,14); Opponent=$case.Name; Problem=''
    }
}
foreach ($mode in @('NPC-midgame', 'PvP-red-midgame', 'NPC-chaos-locked')) {
    $owner = if ($mode -eq 'PvP-red-midgame') { 2 } else { 1 }
    $pvp = $owner -eq 2
    $board = @(1..4 | ForEach-Object { New-TestCard $_ (1 + ($_ % 2)) }) + @(1..5 | ForEach-Object { New-TestCard 0 0 })
    $mine = @(5,7,9 | ForEach-Object { New-TestCard $_ $owner }) + @(New-TestCard 0 0) + @(New-TestCard 0 0)
    $opponent = @(6,8,10 | ForEach-Object { New-TestCard $_ (3-$owner) (-not $pvp) }) + @(New-TestCard 0 0) + @(New-TestCard 0 0)
    if ($mode -eq 'NPC-chaos-locked') { $mine[0].Usable=$false; $mine[2].Usable=$false }
    $fixtures += @{
        Session=2; MyOwner=$owner; CurrentPlayer=$owner; Phase=1; IsPlayerMatch=$pvp;
        Rules=$(if ($mode -eq 'NPC-chaos-locked') { '混乱' } elseif ($pvp) { '全明牌' } else { '' });
        Blue=$(if ($owner -eq 1) { $mine } else { $opponent });
        Red=$(if ($owner -eq 2) { $mine } else { $opponent }); Board=$board;
        NpcIds=@(6,8,10,11,12); Opponent=$mode; Problem=''
    }
}
$fixturePath = Join-Path $testDir 'engine-fixtures.json'
ConvertTo-Json -InputObject @($fixtures) -Depth 12 | Set-Content -LiteralPath $fixturePath -Encoding utf8
$engineProcess = $null
try {
    # Own a separate test process/port; do not attach to or stop the user's normal service.
    $engineProcess = Start-Process -FilePath $EnginePath -ArgumentList @('--host','127.0.0.1','--port',"$Port") -WindowStyle Hidden -PassThru -WorkingDirectory (Split-Path -Parent $EnginePath) -RedirectStandardOutput (Join-Path $testDir 'engine-stdout.log') -RedirectStandardError (Join-Path $testDir 'engine-stderr.log')
    $ready = $false
    for ($attempt=0; $attempt -lt 60; $attempt++) {
        if ($engineProcess.HasExited) { throw "Engine exited with code $($engineProcess.ExitCode)" }
        try {
            $probe = Invoke-WebRequest "http://127.0.0.1:$Port/ai_move" -SkipHttpErrorCheck -TimeoutSec 1
            if ([int]$probe.StatusCode -eq 405) { $ready = $true; break }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'Engine did not become ready' }
    dotnet run --project (Join-Path $PSScriptRoot 'SirenTriad.Tests.csproj') -c Release -- "http://127.0.0.1:$Port" $fixturePath | Tee-Object -FilePath (Join-Path $testDir 'engine-tests.log')
    if ($LASTEXITCODE -ne 0) { throw 'Engine integration tests failed' }
    Get-FileHash -LiteralPath $EnginePath -Algorithm SHA256 | Format-List | Out-String | Set-Content (Join-Path $testDir 'engine-sha256.txt')
}
finally {
    if ($null -ne $engineProcess -and -not $engineProcess.HasExited) {
        # PyInstaller has a child process. Stop only descendants of the process started above.
        try {
            $children = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($engineProcess.Id)"
            foreach ($child in $children) { Stop-Process -Id $child.ProcessId -ErrorAction SilentlyContinue }
        }
        finally { Stop-Process -Id $engineProcess.Id -ErrorAction SilentlyContinue }
    }
}
