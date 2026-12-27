# Loaded inside the guarded lab guest. Check MSI identity independently of file version.
. "$PSScriptRoot\PackageVersion.ps1"

function Get-ProductCode([string]$Package) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $installer.OpenDatabase("$PSScriptRoot\$Package.msi",0)
    $view = $database.OpenView("SELECT Value FROM Property WHERE Property='ProductCode'")
    [void]$view.Execute()
    $code = $view.Fetch().StringData(1)
    [void]$view.Close()
    return $code
}

function Assert-Product([string]$Package, [string]$Expected) {
    $code = Get-ProductCode $Package
    $msiVersion = Get-MsiVersion $Expected
    $entries = @(foreach ($path in 'SOFTWARE','SOFTWARE\WOW6432Node') {
        Get-ChildItem "HKLM:\$path\Microsoft\Windows\CurrentVersion\Uninstall" |
            ForEach-Object { Get-ItemProperty $_.PSPath } | Where-Object DisplayName -eq 'HyperFluent'
    })
    $installer = New-Object -ComObject WindowsInstaller.Installer
    Require ($entries.Count -eq 1 -and $entries[0].PSChildName -eq $code -and
        $installer.ProductState($code) -eq 5 -and $entries[0].WindowsInstaller -eq 1 -and
        $entries[0].DisplayVersion -in $msiVersion,"$msiVersion.0" -and
        (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -ceq $Expected) "sole $Package product $code $Expected"
}

function Assert-Payload([string]$Package = 'Candidate') {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $root = Split-Path $exe
    $files = @{}
    foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force) {
        $files.Add($file.FullName.Substring($root.Length+1).Replace('\','/'),$file)
    }
    $archive = [IO.Compression.ZipFile]::OpenRead("$PSScriptRoot\$Package.zip")
    $prefix = "HyperFluent-$version-win-x64/"
    $count = 0
    try {
        foreach ($entry in $archive.Entries) {
            if (!$entry.Name) { continue }
            if (!$entry.FullName.StartsWith($prefix)) { throw 'Unexpected ZIP root' }
            $relative = $entry.FullName.Substring($prefix.Length)
            $file = $files[$relative]
            if (!$file) { throw "Missing or duplicate $relative" }
            $stream = $entry.Open()
            try { $expected = (Get-FileHash -InputStream $stream).Hash }
            finally { $stream.Dispose() }
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -cne $expected) { throw "Payload mismatch: $relative" }
            $files.Remove($relative)
            $count++
        }
    } finally { $archive.Dispose() }
    Require ($count -gt 0 -and $files.Count -eq 0) "$Package ZIP files=$count extra=$($files.Count)"
}
