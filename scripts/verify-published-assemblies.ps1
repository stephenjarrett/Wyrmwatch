using namespace System.Reflection.Metadata
using namespace System.Reflection.Metadata.Ecma335
using namespace System.Reflection.PortableExecutable

param(
    [Parameter(Mandatory)][string]$InputManifest,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [switch]$RequireIdentical
)
$ErrorActionPreference = 'Stop'

# Use PowerShell's built-in .NET metadata reader. No compilation or execution
# of a temporary verifier or of the assemblies being packaged is necessary.
function Get-PublishedTypeNames([MetadataReader]$Reader) {
    $names = [Collections.Generic.List[string]]::new()
    foreach ($handle in $Reader.TypeDefinitions) {
        $type = $Reader.GetTypeDefinition($handle)
        $name = $Reader.GetString($type.Name)
        while (-not $type.GetDeclaringType().IsNil) {
            $type = $Reader.GetTypeDefinition($type.GetDeclaringType())
            $name = $Reader.GetString($type.Name) + '/' + $name
        }
        $names.Add($Reader.GetString($type.Namespace) + '/' + $name)
    }
    # Cecil can reorder nested types in precompiled libraries.
    $names.Sort([StringComparer]::Ordinal)
    return ,$names
}

function Confirm-AssemblyPreservation([string]$Source, [string]$Published) {
    $before = $after = $null
    try {
        $before = [PEReader]::new([IO.File]::OpenRead($Source))
        $after = [PEReader]::new([IO.File]::OpenRead($Published))
        $original = [PEReaderExtensions]::GetMetadataReader($before)
        $result = [PEReaderExtensions]::GetMetadataReader($after)
        # References and unused type forwarders may change. Definitions must not.
        foreach ($table in 'TypeDef','MethodDef','Field','Property','Event','Param','InterfaceImpl',
                           'GenericParam','GenericParamConstraint','ManifestResource') {
            if ([MetadataReaderExtensions]::GetTableRowCount($original, $table) -ne
                [MetadataReaderExtensions]::GetTableRowCount($result, $table)) {
                throw "Member pruning detected in $Published ($table)."
            }
        }
        $expected = Get-PublishedTypeNames $original
        $actual = Get-PublishedTypeNames $result
        for ($i = 0; $i -lt $expected.Count; $i++) {
            if (-not [string]::Equals($expected[$i], $actual[$i], [StringComparison]::Ordinal)) {
                throw "Type definitions changed in $Published."
            }
        }
    } finally {
        if ($after) { $after.Dispose() }
        if ($before) { $before.Dispose() }
    }
}

$checked = $removed = 0
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($source in Get-Content -LiteralPath $InputManifest) {
    if ([string]::IsNullOrWhiteSpace($source) -or -not $seen.Add($source)) { continue }
    $published = Join-Path $PublishDirectory ([IO.Path]::GetFileName($source))
    if ($RequireIdentical) {
        # Verify every original Windows library, including signed and native dependencies.
        if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $published).Hash) {
            throw "Published library differs from the build input: $published"
        }
    } else {
        if (-not (Test-Path -LiteralPath $published -PathType Leaf)) { $removed++; continue }
        Confirm-AssemblyPreservation $source $published
    }
    $checked++
}
if ($checked -eq 0) { throw 'The publish folder contains none of the input assemblies.' }
if ($RequireIdentical) {
    Write-Host "PASS: $checked Windows libraries match their build inputs byte for byte."
} else {
    Write-Host "PASS: $checked retained assemblies preserve member and resource definitions; $removed unused assemblies omitted."
}
