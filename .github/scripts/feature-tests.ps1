# Runs the test classes that a pull request adds or changes, and no others (feature.yml says why).
#
# The install scripts are code with one test class, and a change to them runs it. What setup.exe is made from has another.
#
# A class runs whole, its parts in other files too. A changed file with no test in it (a fixture,
# tests/Shared) is named in the summary and runs nothing: what it does to the other tests is for the
# release's full run to say.
#
# The solution is built already, in Debug.
param(
  [Parameter(Mandatory)] [string] $Base,   # what the changes are counted from: a commit
  [switch] $List                           # say what would run, and run nothing
)
$ErrorActionPreference = 'Stop'

$changed = @(git diff --name-only --diff-filter=d $Base HEAD -- 'tests/*.cs')
if ($LASTEXITCODE -ne 0) { throw "git diff against $Base failed" }

$classes = [ordered]@{}   # project directory -> names of its classes
$others  = @()
foreach ($file in $changed) {
  $project = ($file -split '/')[0..1] -join '/'
  $text    = Get-Content -LiteralPath $file -Raw
  $isTest  = $text -match '(?m)^\s*\[\w*(Fact|Theory)\b' -and (Test-Path "$project/*.csproj")
  # Without an indent: a helper nested in a test class may have any name, and a filter is "contains".
  $names   = @([regex]::Matches($text, '(?m)^(?:(?:public|internal|sealed|abstract|partial|static|unsafe)\s+)*class\s+(\w+)') |
               ForEach-Object { $_.Groups[1].Value })
  if (-not $isTest) { $others += $file; continue }
  if ($names.Count -eq 0) { throw "$file holds tests and no class could be read from it" }
  $classes[$project] = @(@($classes[$project]) + $names | Where-Object { $_ } | Sort-Object -Unique)
}

if (git diff --name-only $Base HEAD -- install/linux/install.sh install/windows/install.ps1) {
  $project = 'tests/Ameto.Integration.Tests'
  $classes[$project] = @(@($classes[$project]) + 'InstallScriptTests' | Where-Object { $_ } | Sort-Object -Unique)
}

if (git diff --name-only $Base HEAD -- install/windows/ameto.iss install/windows/prepare-setup.ps1) {
  $project = 'tests/Ameto.Integration.Tests'
  $classes[$project] = @(@($classes[$project]) + 'WindowsSetupTests' | Where-Object { $_ } | Sort-Object -Unique)
}

$summary = @('### Tests of this pull request', '')
foreach ($project in $classes.Keys) { $summary += "- ``$project``: $($classes[$project] -join ', ')" }
if ($classes.Count -eq 0) { $summary += 'It changes no test class, so none ran: the solution was built, and the release runs the full suite.' }
if ($others.Count -gt 0)  { $summary += @('', 'Changed, with no test of their own:', '') + @($others | ForEach-Object { '- `' + $_ + '`' }) }
$summary | Write-Host
if ($env:GITHUB_STEP_SUMMARY) { $summary | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8 }
if ($List) { return }

$failed = @()
foreach ($project in $classes.Keys) {
  $filter = ($classes[$project] | ForEach-Object { "FullyQualifiedName~.$_." }) -join '|'
  Write-Host "::group::$project, filter: $filter"
  dotnet test $project -c Debug --no-build --nologo -v minimal --logger trx `
    --blame-hang-timeout 15m --blame-hang-dump-type mini --filter $filter 2>&1 | Tee-Object -Variable output
  $exit = $LASTEXITCODE
  Write-Host '::endgroup::'
  if ($exit -ne 0) { $failed += "$project failed"; continue }

  # Both read as success: a filter that matches no test, and a test that was skipped (tests.yml).
  $tally = [regex]::Match(($output -join "`n"), 'Skipped:\s+(\d+), Total:\s+(\d+)')
  if (-not $tally.Success -or [int]$tally.Groups[2].Value -eq 0) { $failed += "$project ran no test of: $($classes[$project] -join ', ')" }
  elseif ([int]$tally.Groups[1].Value -gt 0) { $failed += "$project skipped $($tally.Groups[1].Value) test(s), where nothing should skip" }
}
$failed | ForEach-Object { Write-Host "::error::$_" }
exit ($failed.Count -gt 0 ? 1 : 0)
