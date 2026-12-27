function Get-PackageVersion([string]$Version, [string]$RcNumber) {
    if ($RcNumber -cmatch '\A[1-9][0-9]?\z') { return "$Version-rc.$RcNumber" }
    if (!$RcNumber -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:GITHUB_EVENT_NAME -ceq 'push' -and
        $env:GITHUB_REF -ceq 'refs/heads/main' -and $env:GITHUB_WORKFLOW_REF -clike '*/.github/workflows/verify.yml@refs/heads/main') {
        return $Version
    }
    throw '本地打包须显式指定 -RcNumber 1..99，每次重建递增'
}

# Used both when building and inside the Windows PowerShell guest.
function Get-MsiVersion([string]$Version) {
    if ($Version -cnotmatch '\A([0-9]+\.[0-9]+\.[0-9]+)(?:-rc\.([1-9][0-9]?))?\z') { throw "Invalid package version: $Version" }
    $base = [version]$Matches[1]
    $rc = $Matches[2]
    if ($base.ToString() -cne $Matches[1] -or $base.Major -gt 255 -or $base.Minor -gt 255 -or $base.Build -gt 654) {
        throw "Invalid MSI version: $Version"
    }
    if ($base -le [version]'0.6.4') {
        if ($rc) { throw "No RC slot for historical MSI: $Version" }
        return $Version
    }
    # Windows Installer ignores revision. Reserve the last of 100 build numbers for CI.
    $slot = if ($rc) { [int]$rc } else { 100 }
    "$($base.Major).$($base.Minor).$($base.Build * 100 + $slot)"
}
