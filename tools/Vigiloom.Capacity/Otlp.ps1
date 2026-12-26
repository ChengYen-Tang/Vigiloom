param(
    [ValidateRange(1, 4)][int]$ProfileId = 1,
    [ValidatePattern('^[1-3](,[1-3]){0,11}$')][string]$Workers = '1,2,3,1',
    [ValidateRange(1, 128)][int]$Lanes = 16
)
$ErrorActionPreference = 'Stop'
$project = "$PSScriptRoot/Vigiloom.Capacity.csproj"
dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

$cache = $null
try {
    $cache = docker run -d -p 127.0.0.1::6379 ghcr.io/microsoft/garnet:2.2.14 --memory 128m --page 4m --index 8m
    if ($LASTEXITCODE -ne 0 -or $cache -notmatch '^[0-9a-f]{64}$') { throw 'Could not start temporary Garnet' }
    $endpoint = docker port $cache 6379/tcp
    if ($LASTEXITCODE -ne 0 -or $endpoint -notmatch '^127\.0\.0\.1:([0-9]+)$') { throw 'Missing ephemeral loopback port' }
    dotnet run --no-build --project $project -c Release -- $ProfileId $Workers paced-otlp $Lanes $($Matches[1])
    if ($LASTEXITCODE -ne 0) { throw 'OTLP workload failed' }
}
finally {
    if ($cache -match '^[0-9a-f]{64}$') {
        docker rm -f -v $cache | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Check temporary container $cache" }
    }
}
