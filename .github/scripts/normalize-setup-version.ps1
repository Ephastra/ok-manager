# Inno Setup pads its fixed-size version strings with spaces. SignPath compares
# them literally. Terminate the strings in place so the installer payload stays
# at its original offset. Run only on the unsigned staging copy, before signing.
param([Parameter(Mandatory)][string]$Path)

$ErrorActionPreference = 'Stop'
$bytes = [IO.File]::ReadAllBytes($Path)
$pe = [System.Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($bytes))
try {
    $header = $pe.PEHeaders.PEHeader
    if ($header.CertificateTableDirectory.Size) { throw 'Installer is already signed' }
    $dir = $header.ResourceTableDirectory
    $start = 0
    if (-not $pe.PEHeaders.TryGetDirectoryOffset($dir, [ref]$start)) { throw 'Missing PE resources' }
    $resources = [Text.Encoding]::Unicode.GetString($bytes, $start, $dir.Size)
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    foreach ($key in 'ProductName', 'ProductVersion') {
        $value = $info.$key
        $trimmed = $value.TrimEnd(' ')
        if ($value -ceq $trimmed) { continue }

        # A String block contains three WORDs, a UTF-16 key, alignment to a
        # DWORD boundary and the UTF-16 value. wValueLength includes the NUL.
        $index = $resources.IndexOf("$key`0", [StringComparison]::Ordinal)
        if ($index -lt 3 -or $index -ne $resources.LastIndexOf("$key`0", [StringComparison]::Ordinal)) {
            throw "Expected exactly one $key resource"
        }
        $keyStart = $start + 2 * $index
        $valueStart = ($keyStart + 2 * ($key.Length + 1) + 3) -band -4
        $size = 2 * ($value.Length + 1)
        if ([BitConverter]::ToUInt16($bytes, $keyStart - 4) -ne $value.Length + 1 -or
            $valueStart + $size -gt $start + $dir.Size -or
            [Text.Encoding]::Unicode.GetString($bytes, $valueStart, $size) -cne "$value`0") {
            throw "Unexpected Inno Setup resource format for $key"
        }
        [BitConverter]::GetBytes([uint16]($trimmed.Length + 1)).CopyTo($bytes, $keyStart - 4)
        [Array]::Clear($bytes, $valueStart + 2 * $trimmed.Length, $size - 2 * $trimmed.Length)
    }
} finally { $pe.Dispose() }
[IO.File]::WriteAllBytes($Path, $bytes)
