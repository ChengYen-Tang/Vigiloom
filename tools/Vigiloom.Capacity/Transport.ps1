$ErrorActionPreference = 'Stop'
dotnet build "$PSScriptRoot/Vigiloom.Capacity.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

$broker = $null
$cache = $null
try {
    $broker = docker run -d --user 100:101 --hostname capacity-rabbit --tmpfs /var/lib/rabbitmq:rw,uid=100,gid=101,mode=755 -p 127.0.0.1::5672 -e RABBITMQ_DEFAULT_USER=vigiloom -e RABBITMQ_DEFAULT_PASS=P@ssw0rd rabbitmq:4.1-alpine
    if ($LASTEXITCODE -ne 0 -or $broker -notmatch '^[0-9a-f]{64}$') { throw 'Could not start temporary RabbitMQ' }
    $cache = docker run -d -p 127.0.0.1::6379 ghcr.io/microsoft/garnet:2.2.14 --memory 128m --page 4m --index 8m
    if ($LASTEXITCODE -ne 0 -or $cache -notmatch '^[0-9a-f]{64}$') { throw 'Could not start temporary Garnet' }
    $rabbitPort = (docker port $broker 5672/tcp).Split(':')[-1]
    $garnetPort = (docker port $cache 6379/tcp).Split(':')[-1]
    Start-Sleep -Seconds 10
    foreach ($attempt in 1..20) {
        docker exec --user 100:101 $broker rabbitmq-diagnostics -q check_running 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Seconds 2
    }
    if ($LASTEXITCODE -ne 0) { throw 'Temporary RabbitMQ did not become ready' }
    dotnet run --no-build --project "$PSScriptRoot/Vigiloom.Capacity.csproj" -c Release -- transport $rabbitPort $garnetPort
    if ($LASTEXITCODE -ne 0) { throw 'Transport check failed' }
}
finally {
    foreach ($id in @($cache, $broker)) {
        if ($id -match '^[0-9a-f]{64}$') {
            docker rm -f -v $id | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning "Check temporary container $id" }
        }
    }
}
