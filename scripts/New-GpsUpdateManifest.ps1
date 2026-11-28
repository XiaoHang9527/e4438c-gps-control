param(
    [Parameter(Mandatory = $true)]
    [string] $Executable,
    [string] $DownloadAddress,
    [string] $ManifestPath,
    [switch] $RequireSignature
)

$ErrorActionPreference = 'Stop'
$binary = Get-Item -LiteralPath $Executable
$product = 'E4438C GPS Control'
$assembly = [Reflection.AssemblyName]::GetAssemblyName($binary.FullName)
if ($binary.PSIsContainer -or $binary.Extension -ne '.exe' -or
    $assembly.Name -notmatch '^E4438C_GPS_v[0-9.]+$' -or $binary.VersionInfo.ProductName -ne $product) {
    throw '请选择已按维护说明编译的 E4438C GPS 控制程序。'
}
$version = $assembly.Version
$label = if ($version.Revision -ne 0) { $version.ToString(4) }
    elseif ($version.Minor -ne 0 -or $version.Build -ne 0) { $version.ToString(3) }
    else { $version.Major.ToString([Globalization.CultureInfo]::InvariantCulture) }
$expected = "E4438C_GPS_v$label"
if ($assembly.Name -ne $expected -or $binary.BaseName -ne $expected) {
    throw "程序集名称、版本和文件名须一致。预期文件名为 $expected.exe。"
}
if (!$DownloadAddress) {
    $DownloadAddress = $binary.Name
} else {
    $uri = $null
    if (![Uri]::TryCreate($DownloadAddress, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -ne 'https' -or $uri.UserInfo -or $uri.Fragment) {
        throw '自定义下载地址须为 HTTPS URL。'
    }
}
if (!$ManifestPath) { $ManifestPath = Join-Path $binary.DirectoryName 'update.json' }
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ManifestPath)
if ([string]::Equals($target, $binary.FullName, [StringComparison]::OrdinalIgnoreCase)) {
    throw '清单不能写入程序文件。'
}
$signature = Get-AuthenticodeSignature -LiteralPath $binary.FullName
if ($signature.Status -ne 'Valid' -and ($RequireSignature -or $signature.Status -ne 'NotSigned')) {
    throw "发布签名未通过 Windows 验证。状态 $($signature.Status)。"
}
$manifest = [ordered]@{
    product = $product
    version = $version.ToString()
    download = $DownloadAddress
    sha256 = (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    size = $binary.Length
}
if ($signature.Status -eq 'Valid') {
    if ($signature.SignatureType -ne 'Authenticode' -or !$signature.SignerCertificate) {
        throw '在线更新要求签名嵌入 EXE，以便其他电脑也能验证。'
    }
    $certificateHash = [Security.Cryptography.SHA256]::Create()
    try {
        $manifest['signerSha256'] = [BitConverter]::ToString(
            $certificateHash.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '').ToLowerInvariant()
    } finally {
        $certificateHash.Dispose()
    }
}
$json = $manifest | ConvertTo-Json
$temporary = "$target.next-$([Guid]::NewGuid().ToString('N'))"
try {
    [IO.File]::WriteAllText($temporary, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    if ([IO.File]::Exists($target)) {
        [IO.File]::Replace($temporary, $target, [NullString]::Value)
    } else {
        [IO.File]::Move($temporary, $target)
    }
    Get-Item -LiteralPath $target
} finally {
    [IO.File]::Delete($temporary)
}
