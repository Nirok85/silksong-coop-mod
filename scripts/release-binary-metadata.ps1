Add-Type -AssemblyName System.Reflection.Metadata

function Assert-ReleaseBinary([string]$DllPath, [string]$PdbPath, [string]$Version, [string]$ExpectedCommit) {
    $name = [IO.Path]::GetFileNameWithoutExtension($DllPath)
    $expected = "$Version.0"
    $dll = [IO.File]::OpenRead($DllPath)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($dll)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $assembly = $metadata.GetAssemblyDefinition()
            if ($metadata.GetString($assembly.Name) -cne $name -or $assembly.Version.ToString() -ne $expected) {
                throw "$name assembly name or version mismatch (expected $expected)"
            }
            $versions = [Diagnostics.FileVersionInfo]::GetVersionInfo($DllPath)
            if ($versions.FileVersion -ne $expected) {
                throw "$name FileVersion is '$($versions.FileVersion)', expected '$expected'"
            }
            if ($versions.ProductVersion -cnotmatch ('^' + [regex]::Escape($Version) + '(?:\+[0-9a-f]{40})?$')) {
                throw "$name ProductVersion '$($versions.ProductVersion)' does not identify version '$Version'"
            }
            if ($ExpectedCommit -and $versions.ProductVersion -cne "$Version+$ExpectedCommit") {
                throw "$name ProductVersion '$($versions.ProductVersion)' does not identify commit '$ExpectedCommit'"
            }

            if ($name -ceq 'SilksongCoop.Mod') {
                $pluginVersion = $null
                foreach ($handle in $metadata.TypeDefinitions) {
                    $type = $metadata.GetTypeDefinition($handle)
                    if ($metadata.GetString($type.Name) -cne 'SilksongCoopPlugin' -or
                        $metadata.GetString($type.Namespace) -cne 'SilksongCoop.Mod') { continue }
                    foreach ($fieldHandle in $type.GetFields()) {
                        $field = $metadata.GetFieldDefinition($fieldHandle)
                        if ($metadata.GetString($field.Name) -cne 'PluginVersion') { continue }
                        $constantHandle = $field.GetDefaultValue()
                        if ($constantHandle.IsNil) { continue }
                        $constant = $metadata.GetConstant($constantHandle)
                        if ($constant.TypeCode -eq [Reflection.Metadata.ConstantTypeCode]::String) {
                            $pluginVersion = [Text.Encoding]::Unicode.GetString($metadata.GetBlobBytes($constant.Value))
                        }
                    }
                }
                if ($pluginVersion -cne $Version) {
                    throw "$name PluginVersion is missing or differs from $Version"
                }
            }

            $codeViewEntries = @($pe.ReadDebugDirectory() | Where-Object { $_.Type -eq 'CodeView' })
            if ($codeViewEntries.Count -ne 1) { throw "$name must have one CodeView record" }
            $record = $codeViewEntries[0]
            $codeView = $pe.ReadCodeViewDebugDirectoryData($record)
            $mappedPrefix = "/_/src/$name/"
            $debugPath = $codeView.Path.Replace('\','/')
            $mappedPdb = $debugPath.StartsWith($mappedPrefix, [StringComparison]::Ordinal) -and
                $debugPath.EndsWith("/$name.pdb", [StringComparison]::Ordinal) -and ($debugPath.Split('/') -cnotcontains '..')
            if (($debugPath -cne "$name.pdb" -and -not $mappedPdb) -or $codeView.Age -ne 1) {
                throw "$name has an unexpected or machine-specific CodeView PDB path"
            }

            $pdbFile = [IO.File]::OpenRead($PdbPath)
            try {
                $pdb = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream($pdbFile)
                try {
                    $symbols = $pdb.GetMetadataReader()
                    $id = [Reflection.Metadata.BlobContentId]::new($symbols.DebugMetadataHeader.Id)
                    if ($id.Guid -ne $codeView.Guid -or $id.Stamp -ne $record.Stamp) {
                        throw "$name DLL and portable PDB do not match"
                    }
                    if ($symbols.Documents.Count -eq 0) { throw "$name has no source documents in its portable PDB" }
                    foreach ($doc in $symbols.Documents) {
                        $path = $symbols.GetString($symbols.GetDocument($doc).Name).Replace('\','/')
                        if (-not $path.StartsWith($mappedPrefix, [StringComparison]::Ordinal) -or
                            ($path.Split('/') -contains '..')) {
                            throw "$name PDB contains a document outside the mapped source directory"
                        }
                    }
                } finally { $pdb.Dispose() }
            } finally { $pdbFile.Dispose() }
        } finally { $pe.Dispose() }
    } finally { $dll.Dispose() }
}
