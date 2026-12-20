# Read-only native DLL approval check for Windows PowerShell 5.1 and PowerShell 7.
param([string]$GameDir = $env:BAROTRAUMA_GAME_DIR)
$ErrorActionPreference = 'Stop'

function Read-BaroXml([string]$File) {
    $doc = [System.Xml.XmlDocument]::new()
    $doc.XmlResolver = $null
    $doc.Load($File)
    return $doc.DocumentElement
}

function Expand-BaroPath([string]$Value, [string]$Base) {
    if ([string]::IsNullOrWhiteSpace($Value)) { throw "Missing path in manifest under $Base" }
    $Value = $Value.Replace('\', '/')
    if ($Value.StartsWith('%ModDir%/', [StringComparison]::OrdinalIgnoreCase)) {
        $Value = [IO.Path]::Combine($Base, $Value.Substring(9))
    }
    return [IO.Path]::GetFullPath([IO.Path]::Combine($GameDir, $Value)).Replace('\', '/')
}

try {
    if (!$GameDir) { throw 'Pass the game directory or set BAROTRAUMA_GAME_DIR' }
    $GameDir = (Get-Item -LiteralPath $GameDir).FullName
    $native = Join-Path $GameDir 'Data/approvedassemblies.xml'
    $approvals = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    if (Test-Path -LiteralPath $native) {
        foreach ($row in (Read-BaroXml $native).ApprovedAssembly) {
            if (!$row.filePath -or $row.hash -notmatch '^[a-f0-9]{7,32}$') { throw "Invalid approval in $native" }
            $approvals[$row.filePath] = $row.hash.ToUpperInvariant()
        }
    }

    $dlls = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $packages = (Read-BaroXml (Join-Path $GameDir 'config_player.xml')).contentpackages
    foreach ($package in @($packages.corepackage) + @($packages.regularpackages.package)) {
        if ($null -eq $package) { continue }
        $list = Expand-BaroPath $package.path $GameDir
        $mod = [IO.Path]::GetDirectoryName($list)
        foreach ($plugin in (Read-BaroXml $list).PluginInfo) {
            if (Test-Path -LiteralPath (Join-Path $mod 'assemblies.sig')) {
                throw "Native signature verification required: $list"
            }
            $info = Expand-BaroPath $plugin.file $mod
            foreach ($entry in (Read-BaroXml $info).ChildNodes) {
                if ($entry.LocalName -notin 'MainAssemblyInfo', 'ExtraAssemblyInfo') { continue }
                if ($entry.platforms) {
                    $platforms = ($entry.platforms -replace '\s','') -split ','
                    if (@($platforms -notmatch '^(Any|Mac|Linux|Windows)$').Count) { throw "Unknown platform in $info" }
                    if ('Any' -notin $platforms -and 'Windows' -notin $platforms) { continue }
                }
                [void]$dlls.Add((Expand-BaroPath $entry.assemblypath $mod))
            }
        }
    }

    $matched = 0
    foreach ($dll in $dlls) {
        $status = 'Missing'
        if (Test-Path -LiteralPath $dll -PathType Leaf) {
            $digest = (Get-FileHash -LiteralPath $dll -Algorithm MD5).Hash
            if ($approvals.ContainsKey($dll)) {
                if ($digest.StartsWith($approvals[$dll])) { $matched++; continue }
                $status = 'Modified'
            } elseif ($approvals.Values | Where-Object { $digest.StartsWith($_) }) {
                $status = 'Moved'
            } else {
                $status = 'New'
            }
        }
        Write-Output "$status  $dll"
    }
    Write-Output "Native client approvals: $matched/$($dlls.Count) matched"
    $names = foreach ($dll in $dlls) { [IO.Path]::GetFileName($dll) }
    if ('BarotraumaMCPClient.dll' -cnotin $names -or 'BarotraumaMCPServer.dll' -cnotin $names) {
        throw 'Check that BarotraumaMCP is enabled and declares both platform DLLs'
    }
    if ($matched -ne $dlls.Count) { exit 1 }
} catch {
    [Console]::Error.WriteLine("Unverified: $_")
    exit 2
}
