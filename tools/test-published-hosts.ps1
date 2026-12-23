#requires -Version 7
# Check both pairs before signing. A managed test alone cannot catch a pre-Main crash.
param([Parameter(Mandatory)][string]$PublishDir)
$ErrorActionPreference = 'Stop'

foreach ($name in 'ScriptManager.App', 'ScriptManager.Agent') {
    foreach ($suffix in '', '.Compat') {
        $file = Join-Path $PublishDir "$name$suffix.exe"
        $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($file))
        try {
            # IMAGE_DEBUG_TYPE_EX_DLLCHARACTERISTICS, bit 0 = CET_COMPAT
            $entries = @($reader.ReadDebugDirectory() | Where-Object { [int]$_.Type -eq 20 })
            if ($entries.Count -ne 1 -or $entries[0].DataSize -lt 1) {
                throw "Missing or ambiguous extended DLL characteristics in $file"
            }
            $flags = $reader.GetEntireImage().GetContent($entries[0].DataPointer, 1)[0]
            $cet = ($flags -band 1) -ne 0
            if ($cet -ne ($suffix -eq '')) { throw "Unexpected CET_COMPAT in $file" }
            Write-Host "$name$suffix.exe CET_COMPAT=$cet"
        }
        finally { $reader.Dispose() }
    }
}
