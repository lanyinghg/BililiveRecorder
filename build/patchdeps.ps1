param(
    [Parameter(Mandatory=$true)][string]$Src,
    [Parameter(Mandatory=$true)][string]$Dst
)

$raw = [System.IO.File]::ReadAllBytes($Src)
$hasBom = ($raw.Length -ge 3 -and $raw[0] -eq 0xEF -and $raw[1] -eq 0xBB -and $raw[2] -eq 0xBF)
$text = [System.Text.Encoding]::UTF8.GetString($raw)
if ($hasBom) { $text = $text.Substring(1) }

$d = $text | ConvertFrom-Json
$key = "BililiveRecorder.CookiePool/1.0.0"
$entry = [pscustomobject]@{
    runtime = [pscustomobject]@{
        'BililiveRecorder.CookiePool.dll' = [pscustomobject]@{ assemblyVersion = '1.0.0.0'; fileVersion = '1.0.0.0' }
    }
}

foreach ($prop in $d.targets.PSObject.Properties) {
    $tgt = $prop.Value
    if (-not $tgt.PSObject.Properties[$key]) {
        $tgt | Add-Member -NotePropertyName $key -NotePropertyValue $entry
    }
    foreach ($name in @('BililiveRecorder.Core/1.0.0', 'BililiveRecorder.Web/1.0.0')) {
        if ($tgt.PSObject.Properties[$name]) {
            $node = $tgt.$name
            if (-not $node.PSObject.Properties['dependencies']) {
                $node | Add-Member -NotePropertyName 'dependencies' -NotePropertyValue ([pscustomobject]@{})
            }
            if (-not $node.dependencies.PSObject.Properties['BililiveRecorder.CookiePool']) {
                $node.dependencies | Add-Member -NotePropertyName 'BililiveRecorder.CookiePool' -NotePropertyValue '1.0.0'
            }
        }
    }
}

if (-not $d.libraries.PSObject.Properties[$key]) {
    $d.libraries | Add-Member -NotePropertyName $key -NotePropertyValue ([pscustomobject]@{ type = 'project'; serviceable = $false; sha512 = '' })
}

$out = $d | ConvertTo-Json -Depth 100 -Compress
$enc = if ($hasBom) { New-Object System.Text.UTF8Encoding($true) } else { New-Object System.Text.UTF8Encoding($false) }
[System.IO.File]::WriteAllText($Dst, $out, $enc)
Write-Host "deps patched: $Dst"
