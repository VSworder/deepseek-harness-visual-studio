# Inspect the finished archive without extracting or loading its assemblies.
# .\tests\check-vsix.ps1 -Path .\artifacts\DeepSeekHarness.VisualStudio.vsix -Version 0.6.0
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$Path, [string]$Version)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Read-VsixIdentity([byte[]]$Bytes) {
    $source = [IO.MemoryStream]::new($Bytes, $false)
    $reader = $null
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    try {
        $reader = [Xml.XmlReader]::Create($source, $settings)
        $xml = [Xml.XmlDocument]::new()
        $xml.XmlResolver = $null
        $xml.Load($reader)
    } catch { throw 'Invalid VSIX manifest XML.' }
    finally {
        if ($reader) { $reader.Dispose() }
        $source.Dispose()
    }
    $ns = [Xml.XmlNamespaceManager]::new($xml.NameTable)
    $ns.AddNamespace('v', 'http://schemas.microsoft.com/developer/vsx-schema/2011')
    $ids = $xml.SelectNodes('/v:PackageManifest/v:Metadata/v:Identity', $ns)
    if ($ids.Count -ne 1 -or $ids[0].Id -cne 'DeepSeekHarness.VisualStudio' -or
        $ids[0].Publisher -cne 'VSworder' -or $ids[0].Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
        throw 'Invalid VSIX identity, publisher or version.'
    }
    $ranges = @('[17.14,18.0)', '[18.10,19.0)')
    $targets = $xml.SelectNodes('/v:PackageManifest/v:Installation/v:InstallationTarget', $ns)
    if ($targets.Count -ne 2) { throw 'Expected exactly two Visual Studio installation targets.' }
    foreach ($target in $targets) {
        $arch = $target.SelectNodes('v:ProductArchitecture', $ns)
        if ($target.Id -cne 'Microsoft.VisualStudio.Community' -or $ranges -cnotcontains $target.Version -or
            $arch.Count -ne 1 -or $arch[0].InnerText -cne 'amd64') {
            throw 'Unexpected Visual Studio installation range or architecture.'
        }
        $ranges = @($ranges | Where-Object { $_ -cne $target.Version })
    }
    return $ids[0].Version
}

function Test-VsixAssembly([byte[]]$Bytes) {
    if ($Bytes.Length -lt 64 -or [BitConverter]::ToUInt16($Bytes, 0) -ne 0x5A4D) { throw 'Invalid DLL header.' }
    $pe = [BitConverter]::ToUInt32($Bytes, 60)
    if ($pe -gt $Bytes.Length - 4 -or [BitConverter]::ToUInt32($Bytes, $pe) -ne 0x4550) {
        throw 'Invalid PE signature.'
    }
    # ASCII preserves byte offsets. The CodeView filename follows the signature
    # and 20 bytes of GUID/age (RSDS), or 12 bytes of offset/timestamp/age (NB10).
    $raw = [Text.Encoding]::ASCII.GetString($Bytes)
    foreach ($record in [regex]::Matches($raw, '(?s)(?:RSDS.{20}|NB10.{12})([^\x00]{1,32767})\x00')) {
        if ($record.Groups[1].Value -match '[\\/].*\.pdb$') {
            throw 'A DLL contains a CodeView PDB path. Check the Release debug settings.'
        }
    }
}

function Test-VsixText([string]$Text) {
    # Require a real path component after a drive. Binary data can decode to
    # punctuation followed by a replacement character. JSON also escapes relative
    # separators in VSIX metadata, so a UNC prefix must begin a separate token.
    if ($Text -match '[a-z]:[\\/](?!/)[^\x00-\x1f\uFFFD<>:"|?*]|[\\/](Users|home|Documents and Settings)[\\/]' -or
        $Text -match '(?<![\w\]\\])\\{2,4}[a-z0-9.-]+\\{1,2}[a-z0-9$]' -or
        $Text.IndexOf($repo, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
        throw 'A VSIX entry contains a local filesystem path. Matched content withheld.'
    }
}

$repo = Split-Path -Parent $PSScriptRoot
$dlls = @('DeepSeekHarness.VS.dll', 'DeepSeekHarness.Bridge.dll', 'DeepSeekHarness.Setup.dll')
$seen = @{}
$actual = $null
try { $zip = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $Path).FullName) }
catch { throw 'Cannot open the VSIX archive.' }
try {
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName
        if ($seen.ContainsKey($name)) { throw 'Duplicate entry in VSIX.' }
        $seen[$name] = $true
        if ($name -match '\.pdb$') { throw 'Unexpected PDB file in VSIX.' }
        if ($name -match '\.dll$' -and $dlls -cnotcontains $name) { throw 'Unexpected DLL in VSIX.' }
        Test-VsixText $name
        $stream = $data = $null
        try {
            $stream = $entry.Open()
            $data = [IO.MemoryStream]::new()
            $stream.CopyTo($data)
            $bytes = $data.ToArray()
        } catch { throw 'Cannot read VSIX entry.' }
        finally {
            if ($stream) { $stream.Dispose() }
            if ($data) { $data.Dispose() }
        }
        if ($name -ceq 'extension.vsixmanifest') { $actual = Read-VsixIdentity $bytes }
        if ($name -match '\.dll$') { Test-VsixAssembly $bytes }
        Test-VsixText ([Text.Encoding]::UTF8.GetString($bytes))
        # A managed string in the user-string heap can start at either byte parity.
        foreach ($offset in 0, 1) {
            if ($bytes.Length -gt $offset) {
                Test-VsixText ([Text.Encoding]::Unicode.GetString($bytes, $offset, $bytes.Length - $offset))
            }
        }
    }
} finally { $zip.Dispose() }
if (-not $actual) { throw 'Missing extension.vsixmanifest.' }
if ($PSBoundParameters.ContainsKey('Version') -and $Version -cne $actual) { throw 'Unexpected VSIX version.' }
foreach ($dll in $dlls) {
    if (-not $seen.ContainsKey($dll)) { throw 'A required DeepSeek Harness DLL is missing.' }
}
Write-Host "VSIX $actual passed identity, x64 target, assembly and path checks."
