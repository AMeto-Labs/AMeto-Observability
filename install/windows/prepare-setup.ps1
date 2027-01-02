#Requires -Version 7
<#
.SYNOPSIS
    Adds to a published server what ameto.iss needs beside it: the two launchers and the list of files.

    Setup keeps the server in one of two folders of the install, program-a and program-b, and
    Ameto.Server.exe above them is a launcher that names the one in use. So an upgrade is one file that
    takes the place of another. ameto.iss says more.

.PARAMETER Folder
    The output of `dotnet publish`, self-contained and NOT a single file.
#>
param([Parameter(Mandatory)] [string] $Folder)

$ErrorActionPreference = 'Stop'
$Folder = (Resolve-Path -LiteralPath $Folder).ProviderPath

# The executable that `dotnet publish` makes is a launcher already. It holds the path of the server's dll,
# from its own folder, in a field of 1024 bytes, and zeros after it.
$exe   = Join-Path $Folder 'Ameto.Server.exe'
$bytes = [System.IO.File]::ReadAllBytes($exe)
$latin = [System.Text.Encoding]::Latin1
$text  = $latin.GetString($bytes)
$field = "Ameto.Server.dll`0"
$at    = $text.IndexOf($field, [StringComparison]::Ordinal)
if ($at -lt 0 -or $text.IndexOf($field, $at + 1, [StringComparison]::Ordinal) -ge 0) {
    throw "$exe does not name Ameto.Server.dll once: is it a single file?"
}
foreach ($name in 'program-a', 'program-b') {
    $path = $latin.GetBytes("$name\$field")
    for ($i = $field.Length - 1; $i -lt $path.Length; $i++) {
        if ($bytes[$at + $i] -ne 0) { throw "$exe has no room for the path of $name." }
    }
    $launcher = [byte[]]$bytes.Clone()
    $path.CopyTo($launcher, $at)
    [System.IO.File]::WriteAllBytes((Join-Path $Folder "launcher-$name.exe"), $launcher)
}

# What setup puts into the folder, one path a line: the next upgrade removes these, and nothing else.
$list = Join-Path $Folder 'program.txt'
$left = 'Ameto.Server.exe', 'config.yml', 'launcher-program-a.exe', 'launcher-program-b.exe', 'program.txt'
$files = Get-ChildItem -LiteralPath $Folder -Recurse -Force -File |
    ForEach-Object { [System.IO.Path]::GetRelativePath($Folder, $_.FullName) } | Where-Object { $_ -notin $left } | Sort-Object
[System.IO.File]::WriteAllLines($list, [string[]]$files)
