<#
Runs one part of the whole test suite. tests.yml starts every part at the same time, each on its own machine: in one
piece the suite passed GitHub's 3-hour limit on 2026-12-17 and was stopped with no failed test.

Every part lists ALL the tests of the same build and divides the test classes the same way, so the parts together are
every class exactly once. A part succeeds only when dotnet test succeeds AND the number of tests that passed is the
number listed for its classes: a test that was skipped or never started stops the release, like a failed one.

  Run-TestPart.ps1 -Part 1 -Parts 4                          run part 1 of 4 (the solution is already built)
  Run-TestPart.ps1 -Part 1 -Parts 4 -ListFile x -PlanOnly    only print the classes of part 1, from a saved listing
#>
param(
    [Parameter(Mandatory = $true)][int]$Part,
    [Parameter(Mandatory = $true)][int]$Parts,
    [string]$ListFile = '',
    [switch]$PlanOnly
)
$ErrorActionPreference = 'Stop'
$project = 'tests/IPRO.IntegrationTests'
$namespace = 'IPRO.IntegrationTests.'

if ($Parts -lt 1 -or $Part -lt 1 -or $Part -gt $Parts) { Write-Host "::error::there is no part $Part of $Parts"; exit 1 }

if ($ListFile) {
    $listing = @(Get-Content -LiteralPath $ListFile -Encoding UTF8)
}
else {
    $listing = @(dotnet test $project --no-build -nologo --list-tests)
    if ($LASTEXITCODE -ne 0) { Write-Host '::error::the tests could not be listed'; exit 1 }
}

# The test names are the indented lines. One this script cannot place must not be dropped in silence.
$counts = @{}
foreach ($line in $listing) {
    if ($line -notmatch '^\s+\S') { continue }
    $name = $line.Trim()
    if (-not $name.StartsWith($namespace, [StringComparison]::Ordinal)) { Write-Host "::error::not a test name: $name"; exit 1 }
    $method = $name.Split('(')[0]
    $class = $method.Substring(0, $method.LastIndexOf('.'))
    $counts[$class] = 1 + [int]$counts[$class]
}
if ($counts.Count -eq 0) { Write-Host '::error::no tests were listed'; exit 1 }

# The biggest classes first, each to the part with the fewest tests so far; names break ties, so every machine agrees.
$names = [string[]]@($counts.Keys)
[Array]::Sort($names, [StringComparer]::Ordinal)
$sizes = @($counts.Values | Sort-Object -Descending -Unique)
$weights = New-Object 'int[]' $Parts
$mine = New-Object 'System.Collections.Generic.List[string]'
foreach ($size in $sizes) {
    foreach ($class in $names) {
        if ($counts[$class] -ne $size) { continue }
        $lightest = 0
        for ($i = 1; $i -lt $Parts; $i++) { if ($weights[$i] -lt $weights[$lightest]) { $lightest = $i } }
        $weights[$lightest] += $size
        if ($lightest -eq $Part - 1) { $mine.Add($class) }
    }
}
$expected = $weights[$Part - 1]
$all = ($weights | Measure-Object -Sum).Sum
Write-Host "part $Part of ${Parts}: $($mine.Count) of $($counts.Count) classes, $expected of $all tests"
if ($mine.Count -eq 0) { Write-Host '::error::this part has no tests'; exit 1 }
if ($PlanOnly) { $mine | ForEach-Object { Write-Output $_ }; exit 0 }

$filter = ($mine | ForEach-Object { "FullyQualifiedName~$_." }) -join '|'
dotnet test $project --no-build -nologo --filter $filter --logger 'trx;LogFileName=tests.trx' --results-directory TestResults
$testExit = $LASTEXITCODE
if ($testExit -ne 0) { Write-Host "::error::part $Part failed"; exit $testExit }

[xml]$trx = Get-Content -LiteralPath 'TestResults/tests.trx' -Raw -Encoding UTF8
$passed = [int]$trx.TestRun.ResultSummary.Counters.passed
if ($passed -ne $expected) { Write-Host "::error::part ${Part}: $passed tests passed, $expected were listed"; exit 1 }
Write-Host "part ${Part}: all $passed tests passed"
exit 0
