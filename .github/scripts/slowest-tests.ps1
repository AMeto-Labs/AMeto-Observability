# The slowest tests and classes of a run, from its .trx files, as Markdown for the job's summary.
param(
  [string] $Root = 'tests',
  [string] $Title = 'tests',
  [int]    $Top = 20
)

$rows = foreach ($file in Get-ChildItem -Path $Root -Recurse -Filter *.trx -File) {
  $trx = New-Object System.Xml.XmlDocument
  $trx.Load($file.FullName)
  $class = @{}
  foreach ($t in $trx.TestRun.TestDefinitions.UnitTest) { $class[$t.id] = $t.TestMethod.className }
  foreach ($r in $trx.TestRun.Results.UnitTestResult) {
    if (-not $r.duration) { continue }
    [pscustomobject]@{ Class = $class[$r.testId]; Name = $r.testName; Seconds = ([timespan] $r.duration).TotalSeconds }
  }
}
$rows = @($rows)
if ($rows.Count -eq 0) { "No .trx results under ``$Root``."; return }

# Theory arguments hold anything: a line break, a pipe or a backtick would break the table.
function Cell([string] $text) {
  $text = $text -replace '[\r\n]+', ' ' -replace '\|', '/' -replace '`', "'"
  if ($text.Length -gt 180) { $text = $text.Substring(0, 180) + '...' }
  "``$text``"
}
function Seconds([double] $s) { $s.ToString('F1', [cultureinfo]::InvariantCulture) }

"### Slowest of $Title"
''
"$($rows.Count) tests, $(Seconds ($rows | Measure-Object Seconds -Sum).Sum) s in all."
''
'| s | test |'
'|--:|:--|'
$rows | Sort-Object Seconds -Descending | Select-Object -First $Top | ForEach-Object { "| $(Seconds $_.Seconds) | $(Cell $_.Name) |" }
''
'| s | tests | class |'
'|--:|--:|:--|'
$rows | Group-Object Class | ForEach-Object {
  [pscustomobject]@{ Name = $_.Name; Count = $_.Count; Seconds = ($_.Group | Measure-Object Seconds -Sum).Sum }
} | Sort-Object Seconds -Descending | Select-Object -First 10 | ForEach-Object { "| $(Seconds $_.Seconds) | $($_.Count) | $(Cell $_.Name) |" }
