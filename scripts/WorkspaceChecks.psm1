#requires -Version 7.0
Set-StrictMode -Version Latest

function Test-PathInDirectory {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Directory
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $parent = [System.IO.Path]::GetFullPath($Directory).TrimEnd([char[]]'\/')
    return $fullPath.Equals($parent, [System.StringComparison]::OrdinalIgnoreCase) -or
        $fullPath.StartsWith("$parent\", [System.StringComparison]::OrdinalIgnoreCase)
}

Export-ModuleMember -Function Test-PathInDirectory
