function Get-ConsoleInstallerMetadata([string]$Setup, [string]$Zip, [string]$Version) {
    if ($Version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z' -or $Version.Length -gt 64) {
        throw 'Invalid Console display version.'
    }
    $setupItem = Get-Item -LiteralPath $Setup
    if ($setupItem -isnot [IO.FileInfo] -or ($setupItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $setupItem.Length -lt 1 -or $setupItem.Length -gt 256MB) {
        throw 'Expected a regular Console installer of at most 256 MiB.'
    }
    $file = [Diagnostics.FileVersionInfo]::GetVersionInfo($setupItem.FullName)
    $fileVersion = [version]::new($file.FileMajorPart, $file.FileMinorPart, $file.FileBuildPart, $file.FilePrivatePart)
    if ($file.ProductName.Trim() -cne 'NPEduConsole' -or $file.ProductVersion.Trim() -cne $Version -or
        $fileVersion.ToString(3) -cne $Version.Split('-')[0] -or
        ($Version.Contains('-') -and ($fileVersion.Revision -le 0 -or $fileVersion.Revision -ge 65535)) -or
        (!$Version.Contains('-') -and $fileVersion.Revision -ne 65535)) {
        throw 'Console installer product or Windows file version does not match the ZIP release.'
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        $members = @($archive.Entries | Where-Object FullName -CEQ 'NPEduConsole.App.exe')
        if ($members.Count -ne 1 -or $members[0].Length -lt 1) { throw 'Console ZIP does not contain its main EXE.' }
        $member = $members[0].Open()
        try { $appHash = (Get-FileHash -InputStream $member -Algorithm SHA256).Hash.ToLowerInvariant() }
        finally { $member.Dispose() }
    } finally { $archive.Dispose() }

    return [ordered]@{
        schemaVersion = 1
        product = 'NPEduConsole'
        kind = 'inno-setup'
        platform = 'win-x64'
        version = $Version
        fileVersion = $fileVersion.ToString(4)
        fileName = "NPEduConsole-$Version-win-x64-setup.exe"
        sizeBytes = $setupItem.Length
        sha256 = (Get-FileHash -LiteralPath $setupItem.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        appSha256 = $appHash
    }
}
