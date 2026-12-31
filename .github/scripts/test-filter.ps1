# The `dotnet test --filter` of one part of the suite, or nothing when the part runs its whole project.
#
# .github/test-shards.json names, for a project cut into parts, the classes (or Class.Method) of each
# part BUT ONE. The part of that project it does not name is the rest: everything no list has. So a
# new test class runs in the rest without anyone listing it, and a test cannot be in no part.
param(
  [Parameter(Mandatory)] [string] $Project,
  [Parameter(Mandatory)] [string] $Part
)

$file   = Join-Path $PSScriptRoot '../test-shards.json'
$shards = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
$lists  = $shards.PSObject.Properties[$Project]
if (-not $lists) { return }

# '.Name.' and not 'Name': a filter's ~ is "contains", and one class's name may begin another's.
function Term([string] $name) { if ($name.Contains('.')) { ".$name" } else { ".$name." } }

$mine = $lists.Value.PSObject.Properties[$Part]
if ($mine) {
  (@($mine.Value) | ForEach-Object { "FullyQualifiedName~$(Term $_)" }) -join '|'
} else {
  (@($lists.Value.PSObject.Properties | ForEach-Object { $_.Value }) | ForEach-Object { "FullyQualifiedName!~$(Term $_)" }) -join '&'
}
