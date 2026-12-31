param(
    [Parameter(Mandatory)][ValidateSet('6.0.2.47','6.0.0.39')][string]$Version,
    [Parameter(Mandatory)][string]$Archive,
    [string]$ImageDirectory
)

$ErrorActionPreference = 'Stop'
if ($ImageDirectory) { Add-Type -AssemblyName System.Drawing }
$expected = if ($Version -eq '6.0.2.47') { 1904 } else { 1700 }
$entries = @(& "$env:SystemRoot\System32\tar.exe" -tf (Resolve-Path -LiteralPath $Archive).Path)
if ($LASTEXITCODE -ne 0 -or $entries.Count -ne $expected) { throw "Unexpected archive inventory for $Version" }
$files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$images = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($entry in $entries) {
    if ($entry -cnotmatch '^([a-zA-Z0-9_]+)_(Light|Dark)(@[0-9]+)?\.png$' -or !$files.Add($entry)) {
        throw "Unexpected or duplicate image name: $entry"
    }
    [void]$images.Add($Matches[1])
    if ($ImageDirectory) {
        $path = Join-Path $ImageDirectory $entry
        $item = Get-Item -LiteralPath $path
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Redirected image: $entry" }
        $stream = [IO.File]::OpenRead($item.FullName)
        try {
            $header = [byte[]]::new(8)
            if ($stream.Read($header, 0, 8) -ne 8 -or [BitConverter]::ToString($header) -ne '89-50-4E-47-0D-0A-1A-0A') {
                throw "Invalid PNG header: $entry"
            }
            $stream.Position = 0
            $image = [Drawing.Image]::FromStream($stream, $false, $true)
            try {
                if ($image.RawFormat.Guid -ne [Drawing.Imaging.ImageFormat]::Png.Guid) {
                    throw "Unexpected image format: $entry"
                }
                [void]$image.GetPixel($image.Width - 1, $image.Height - 1)
            } finally { $image.Dispose() }
        } finally { $stream.Dispose() }
    }
}
if ($images.Count * 34 -ne $expected) { throw 'Unexpected number of OSD image groups' }
foreach ($image in $images) {
    foreach ($theme in 'Dark','Light') {
        for ($percent = 100; $percent -le 500; $percent += 25) {
            $suffix = if ($percent -eq 100) { '' } else { "@$percent" }
            $name = "$($image)_$theme$suffix.png"
            if ($name -ceq 'TouchScreenOn_Dark.png') { $name = 'TouchScreenOn_Dark@100.png' }
            if (!$files.Contains($name)) { throw "Missing variant: $name" }
        }
    }
}
foreach ($base in 'CapsLock','NumLock','FnLock','DisFre60','NewLongBatteryMode','WorkloadTurbo') {
    if (!$images.Contains($base)) { throw "Missing OSD group: $base" }
}
if ($images.Contains('WorkloadTurbo_En') -ne ($Version -eq '6.0.2.47')) { throw 'Wrong language set' }
"$Version OSD PASS: $($files.Count) PNG entries, $($images.Count) groups, checked directory: $([bool]$ImageDirectory)"
