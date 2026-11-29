$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$temporary = Join-Path $root ('.vigiloom-ci-' + [guid]::NewGuid().ToString('N') + '.slnx')
try {
    [xml]$solution = Get-Content -LiteralPath (Join-Path $root 'Vigiloom.slnx') -Raw
    $webTests = @($solution.SelectNodes('//Project[@Path]') | Where-Object {
        [IO.Path]::GetFileNameWithoutExtension($_.GetAttribute('Path')) -eq 'Vigiloom.Web.Tests'
    })
    if ($webTests.Count -ne 1) { throw 'Expected exactly one Web test project in the solution.' }
    $null = $webTests[0].ParentNode.RemoveChild($webTests[0])
    $solution.Save($temporary)
    & dotnet test $temporary --configuration Release --no-build --no-restore -m:2
    if ($LASTEXITCODE -ne 0) { throw "Service tests failed with exit code $LASTEXITCODE." }
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force -ErrorAction Stop }
}
