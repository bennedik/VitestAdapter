# End-to-end check of the packed NuGet package: builds samples/Sample.VitestTests against
# artifacts/packages, runs it with dotnet test and compares the outcome counts with what
# the fixture project (tests/fixtures/sample) is known to produce.
# Run after: dotnet pack src/Bennedik.VitestAdapter -c Release
#            npm ci (in tests/fixtures/sample)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$sample = Join-Path $root 'samples/Sample.VitestTests'
$results = Join-Path $sample 'TestResults'

# The sample restores into its own package folder; drop the cached adapter so the fresh build is used.
Remove-Item -Recurse -Force (Join-Path $root 'artifacts/sample-packages/bennedik.vitestadapter') -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force $results -ErrorAction SilentlyContinue

# The fixture contains failing tests on purpose, so dotnet test exits with 1 here.
dotnet test $sample --logger 'trx;LogFileName=sample.trx' --results-directory $results
if ($LASTEXITCODE -ne 1) { throw "dotnet test exited with $LASTEXITCODE; expected 1 (the fixture has failing tests)." }

[xml]$trx = Get-Content (Join-Path $results 'sample.trx')
$counters = $trx.TestRun.ResultSummary.Counters
# Skipped tests count as not executed: 182 - 178 = 4 (it.skip twice, it.todo, it.runIf).
$expected = [ordered]@{ total = 182; executed = 178; passed = 169; failed = 9 }
$failures = @()
foreach ($name in $expected.Keys) {
    $actual = [int]$counters.$name
    if ($actual -ne $expected[$name]) { $failures += "$name = $actual, expected $($expected[$name])" }
}
if ($failures) { throw "Unexpected results: $($failures -join '; ')" }
Write-Host "Sample run OK: $($expected.total) results with the expected outcomes."
# $LASTEXITCODE is still dotnet test's 1, and CI fails a PowerShell step on it.
exit 0
