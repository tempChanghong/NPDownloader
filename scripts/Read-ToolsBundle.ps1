function Read-MetadataEntry([IO.Compression.ZipArchiveEntry]$Entry) {
    # Size limits are checked before allocation. Never expand an entry onto disk.
    $bytes = [byte[]]::new([int]$Entry.Length)
    $stream = $Entry.Open()
    try {
        $position = 0
        while ($position -lt $bytes.Length) {
            $count = $stream.Read($bytes, $position, $bytes.Length - $position)
            if (!$count) { throw 'Truncated release metadata.' }
            $position += $count
        }
        if ($stream.ReadByte() -ne -1) { throw 'Release metadata exceeds its declared length.' }
    } finally { $stream.Dispose() }
    return ,$bytes
}

function Get-BundleRelease([string]$Path, [Security.Cryptography.RSA]$Key, [uri]$DirectoryUri) {
    $item = Get-Item -LiteralPath $Path
    if ($item -isnot [IO.FileInfo]) { throw "Expected a ZIP file: $Path" }
    $file = [IO.File]::Open($item.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $size = $file.Length
        if ($size -lt 1 -or $size -gt 4GB) { throw 'Release ZIP exceeds the supported size range.' }
        $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $limits = [Collections.Generic.Dictionary[string,long]]::new([StringComparer]::Ordinal)
            $limits.Add('release.manifest',2048)
            $limits.Add('release.sig',1024)
            $limits.Add('setup.exe',[Math]::Min([long]4GB, $size + 16MB))
            if ($zip.Entries.Count -ne 3) { throw 'Release ZIP must contain exactly three entries.' }
            foreach ($entry in $zip.Entries) {
                if (!$limits.ContainsKey($entry.FullName) -or $entry.Length -lt 1 -or $entry.Length -gt $limits[$entry.FullName]) {
                    throw 'Invalid, duplicated or oversized release ZIP entry.'
                }
                $null = $limits.Remove($entry.FullName)
            }
            $manifest = Read-MetadataEntry $zip.GetEntry('release.manifest')
            $signature = Read-MetadataEntry $zip.GetEntry('release.sig')
            if ($signature.Length * 8 -ne $Key.KeySize -or !$Key.VerifyData($manifest, $signature,
                    [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
                throw 'Release metadata is not signed by the expected publisher.'
            }
            $lines = [Text.UTF8Encoding]::new($false, $true).GetString($manifest).Split([char]10)
            $ordinal = [StringComparer]::Ordinal
            if ($lines.Length -ne 7 -or !$ordinal.Equals($lines[0],'NPDownloader-release-v1') -or
                !$ordinal.Equals($lines[1],'NPEduTools') -or !$ordinal.Equals($lines[2],'win-x64') -or $lines[4] -cnotmatch '\A[0-9a-f]{64}\z' -or
                $lines[5] -cnotmatch '\A[0-9a-f]{64}\z' -or $lines[6].Length -ne 0) { throw 'Invalid signed release manifest.' }
            $version = [version]::new()
            if (![version]::TryParse($lines[3], [ref]$version) -or $version.Revision -lt 0 -or
                !$ordinal.Equals($version.ToString(4),$lines[3]) -or $version.Major -gt 65535 -or
                $version.Minor -gt 65535 -or $version.Build -gt 65535 -or $version.Revision -gt 65535) {
                throw 'Invalid four-part release version.'
            }
            $setup = $zip.GetEntry('setup.exe')
            $inputStream = $setup.Open()
            $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
            try {
                $buffer = [byte[]]::new(128KB)
                [long]$total = 0
                while (($count = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $total += $count
                    if ($total -gt $setup.Length) { throw 'Installer exceeds its declared length.' }
                    $hash.AppendData($buffer, 0, $count)
                }
                if ($total -ne $setup.Length -or [Convert]::ToHexString($hash.GetHashAndReset()) -ine $lines[4]) {
                    throw 'Installer does not match the signed release metadata.'
                }
            } finally { $hash.Dispose(); $inputStream.Dispose() }
        } finally { $zip.Dispose() }
        $file.Position = 0
        $digest = (Get-FileHash -InputStream $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $result = [ordered]@{version=$version.ToString(4);sha256=$digest;sizeBytes=$size}
        if ($DirectoryUri) {
            $url = [uri]::new($DirectoryUri, [uri]::EscapeDataString($item.Name)).AbsoluteUri
            if ($url.Length -gt 2048) { throw 'Release URL exceeds the KV limit.' }
            $result.url = $url
        }
        return $result
    } finally { $file.Dispose() }
}
