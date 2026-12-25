param(
    [Parameter(Mandatory)][string]$Archive,
    [ValidateSet('IPA','INPUT','LINKED')][string]$Stage = 'IPA'
)
$ErrorActionPreference = 'Stop'

# Inspect the shipped Mono metadata without loading any code from the IPA.
function Test-DriveApi([string]$Assembly, [string]$Namespace, [string]$TypeName, [hashtable]$Required) {

    $stream = [IO.MemoryStream]::new()
    try {
        if ($Stage -eq 'IPA') {
            $entry = $zip.GetEntry("Payload/iOS.app/$Assembly.dll")
            if (!$entry) { throw "Missing $Assembly.dll" }
            $source = $entry.Open()
        } else { $source = [IO.File]::OpenRead($Archive) }
        try { $source.CopyTo($stream) } finally { $source.Dispose() }
        $stream.Position = 0
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            if ($Assembly -eq 'System.ComponentModel.TypeConverter') {
                # Match the static Type overload, not the similarly named Object overload.
                $tokens = @{}
                foreach ($table in @('TypeDefinitions', 'TypeReferences')) {
                    $row = 0
                    foreach ($handle in $metadata.$table) {
                        $row++
                        if ($table -eq 'TypeDefinitions') {
                            $type = $metadata.GetTypeDefinition($handle)
                            $tag = 0
                        } else {
                            $type = $metadata.GetTypeReference($handle)
                            $tag = 1
                        }
                        $key = $metadata.GetString($type.Namespace) + '.' + $metadata.GetString($type.Name)
                        if ($key -notin @('System.ComponentModel.TypeDescriptionProvider','System.Type','System.Attribute')) { continue }
                        $token = [System.Reflection.Metadata.BlobBuilder]::new()
                        $token.WriteCompressedInteger(4 * $row + $tag)
                        $tokens[$key] = [Convert]::ToHexString($token.ToArray())
                    }
                }
                if ($tokens.Count -ne 3) { throw 'Missing BaseLib type converter signature types' }
                $Required['AddAttributes'] = '000212' + $tokens['System.ComponentModel.TypeDescriptionProvider'] +
                    '12' + $tokens['System.Type'] + '1D12' + $tokens['System.Attribute']
            }
            if ($Assembly -eq 'System.Linq') {
                # TypeRef row numbers change during trimming. Encode the actual TypeDefOrRef
                # for each IEnumerable rather than accepting another overload with the same name.
                $row = 0
                $refs = @{}
                foreach ($id in $metadata.TypeReferences) {
                    $row++
                    $t = $metadata.GetTypeReference($id)
                    $full = $metadata.GetString($t.Namespace) + '.' + $metadata.GetString($t.Name)
                    if ($full -notin @('System.Collections.Generic.IEnumerable`1','System.Collections.IEnumerable')) { continue }
                    $blob = [System.Reflection.Metadata.BlobBuilder]::new()
                    $blob.WriteCompressedInteger(4 * $row + 1)
                    $refs[$full] = [Convert]::ToHexString($blob.ToArray())
                }
                $generic = $refs['System.Collections.Generic.IEnumerable`1']
                $plain = $refs['System.Collections.IEnumerable']
                if (!$generic -or !$plain) { throw "Missing LINQ IEnumerable references in $Stage" }
                $sequence = "1512${generic}011E00"
                $Required['FirstOrDefault'] = "1001011E00$sequence"
                $Required['OfType'] = "100101${sequence}12$plain"
            }
            $seen = @{}
            $typeRow = 0
            foreach ($handle in $metadata.TypeDefinitions) {
                $typeRow++
                $type = $metadata.GetTypeDefinition($handle)
                if ($metadata.GetString($type.Name) -cne $TypeName -or
                    $metadata.GetString($type.Namespace) -cne $Namespace) { continue }
                if ($Namespace -eq 'System.Globalization' -and $TypeName -eq 'CultureInfo') {
                    # static void set_DefaultThreadCurrentCulture(class CultureInfo)
                    $typeToken = [System.Reflection.Metadata.BlobBuilder]::new()
                    $typeToken.WriteCompressedInteger(4 * $typeRow)
                    $Required['set_DefaultThreadCurrentCulture'] = '00010112' + [Convert]::ToHexString($typeToken.ToArray())
                }
                foreach ($id in $type.GetMethods()) {
                    $method = $metadata.GetMethodDefinition($id)
                    $name = $metadata.GetString($method.Name)
                    if (!$Required.ContainsKey($name)) { continue }
                    $signature = [Convert]::ToHexString($metadata.GetBlobBytes($method.Signature))
                    $seen[$name] += " [$signature $($method.Attributes)]"
                    if ($signature -ceq $Required[$name] -and
                        ($method.Attributes -band [Reflection.MethodAttributes]::MemberAccessMask) -eq [Reflection.MethodAttributes]::Public) {
                        $Required.Remove($name)
                    }
                }
            }
            foreach ($name in $Required.Keys) {
                $actual = if ($seen.ContainsKey($name)) { $seen[$name] } else { 'no matching method name' }
                Write-Output "API $Stage $Namespace.$TypeName.$name expected public $($Required[$name]); observed: $actual"
            }
            if ($Required.Count) { throw "API $Stage check failed: $Namespace.$TypeName.$($Required.Keys -join ', ')" }
            Write-Output "Verified $Stage $Namespace.$TypeName"
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

function Test-BootApi {
    $missing = @()
    foreach ($probe in @(
        @{ Namespace='System'; TypeName='Environment'; Required=@{GetCommandLineArgs='00001D0E'} }
        @{ Namespace='System.Globalization'; TypeName='CultureInfo'; Required=@{set_DefaultThreadCurrentCulture='self'} }
        @{ Namespace='System.Runtime.CompilerServices'; TypeName='TaskAwaiter'; Required=@{get_IsCompleted='200002'} }
    )) {
        try { Test-DriveApi -Assembly System.Private.CoreLib @probe }
        catch { $missing += $_.Exception.Message }
    }
    if ($missing.Count) { throw ($missing -join ' / ') }
}

# A type preserved in CoreLib can still be unreachable through a trimmed facade.
function Test-RuntimeFacade([IO.Stream]$source) {
    $stream = [IO.MemoryStream]::new()
    try {
        $source.CopyTo($stream)
        $stream.Position = 0
        $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $needed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($name in @('System.Runtime.CompilerServices.RequiredMemberAttribute',
                    'System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute',
                    'System.Runtime.CompilerServices.ModuleInitializerAttribute','System.Threading.Lock')) {
                [void]$needed.Add($name)
            }
            foreach ($handle in $md.ExportedTypes) {
                $type = $md.GetExportedType($handle)
                if (!$type.IsForwarder -or $type.Implementation.Kind -ne 'AssemblyReference') { continue }
                $target = $md.GetAssemblyReference([System.Reflection.Metadata.AssemblyReferenceHandle]$type.Implementation)
                if ($md.GetString($target.Name) -ceq 'System.Private.CoreLib') {
                    [void]$needed.Remove($md.GetString($type.Namespace) + '.' + $md.GetString($type.Name))
                }
            }
            if ($needed.Count) { throw "Missing System.Runtime forwards: $($needed -join ', ')" }
            Write-Output 'Verified System.Runtime forwards 4/4'
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

if ($Stage -ne 'IPA') {
    Test-BootApi
    Test-DriveApi System.Private.CoreLib System.Runtime.CompilerServices Unsafe @{SizeOf='10010008'}
    exit 0
}

$zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
try {
    Test-BootApi
    if ($env:AIRSPIRE_DEVICE_FAMILY -eq 'modlab') {
        Test-DriveApi System.ComponentModel.TypeConverter System.ComponentModel TypeDescriptor @{}
    }
    $facade = $zip.GetEntry('Payload/iOS.app/System.Runtime.dll').Open()
    try { Test-RuntimeFacade $facade } finally { $facade.Dispose() }
    Test-DriveApi System.Private.CoreLib System.Runtime.CompilerServices RequiredMemberAttribute @{'.ctor'='200001'}
    Test-DriveApi System.Private.CoreLib System.Diagnostics.CodeAnalysis SetsRequiredMembersAttribute @{'.ctor'='200001'}
    # Mono resolves attribute constructors even when the caller filters for a Godot attribute.
    Test-DriveApi System.Private.CoreLib System.Runtime.CompilerServices ExtensionAttribute @{'.ctor'='200001'}
    Test-DriveApi System.Private.CoreLib System.CodeDom.Compiler GeneratedCodeAttribute @{'.ctor'='2002010E0E'}
    Test-DriveApi System.Linq System.Linq Enumerable @{}
    # Check definitions, not the forwarding entries left behind in System.Runtime.
    [xml]$keep = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'GodotTypes.xml')
    $missing = [Collections.Generic.List[string]]::new()
    foreach ($group in $keep.linker.assembly) {
        $entry = $zip.GetEntry("Payload/iOS.app/$($group.fullname).dll")
        if (!$entry) { throw "Missing $($group.fullname).dll" }
        $stream = [IO.MemoryStream]::new()
        try {
            $source = $entry.Open()
            try { $source.CopyTo($stream) } finally { $source.Dispose() }
            $stream.Position = 0
            $reader = [System.Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
                $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                foreach ($handle in $md.TypeDefinitions) {
                    $t = $md.GetTypeDefinition($handle)
                    [void]$names.Add($md.GetString($t.Namespace) + '.' + $md.GetString($t.Name))
                }
                foreach ($type in $group.type) {
                    if (!$names.Contains($type.fullname)) { $missing.Add($type.fullname) }
                }
            } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
    }
    if ($missing.Count) {
        Write-Output ($missing -join ', ')
        throw "Missing $($missing.Count) GodotSharp dependency definitions in IPA"
    }
    Write-Output "Verified GodotSharp dependency definitions"
    # ECMA-335 signatures: instance void(string), instance string(), instance int32(), static bool().
    Test-DriveApi System.IO.FileSystem.DriveInfo System.IO DriveInfo @{'.ctor'='2001010E'; get_Name='20000E'}
    Test-DriveApi System.Private.CoreLib System String @{get_Length='200008'}
    Test-DriveApi System.Private.CoreLib System OperatingSystem @{IsWindows='000002'}
    # Signatures used by the separately compiled text primitive probe.
    Test-DriveApi System.Private.CoreLib System.Runtime.CompilerServices Unsafe @{
        As='100201101E01101E00'; SizeOf='10010008'
        ReadUnaligned='1001011E001005'; AddByteOffset='100102101E00101E0018'
    }
} finally { $zip.Dispose() }
