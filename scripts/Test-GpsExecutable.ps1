param(
    [Parameter(Mandatory = $true)]
    [string] $Executable,
    [string] $ManifestPath
)

$ErrorActionPreference = 'Stop'
$binary = Get-Item -LiteralPath $Executable
if ($binary.PSIsContainer -or $binary.Extension -ne '.exe') {
    throw '请选择实际双击的 EXE。若从快捷方式启动，请使用其目标文件路径。'
}
$ManifestPath = if ($ManifestPath) { $ManifestPath } else { Join-Path $binary.DirectoryName 'update.json' }
$manifest = Get-Content -Raw -LiteralPath $ManifestPath | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath $binary.FullName -Algorithm SHA256).Hash
$signature = Get-AuthenticodeSignature -LiteralPath $binary.FullName
$streams = Get-Item -LiteralPath $binary.FullName -Stream * -ErrorAction SilentlyContinue
$zoneStream = $streams | Where-Object Stream -eq 'Zone.Identifier'
$zone = if ($zoneStream) {
    Get-Content -LiteralPath $binary.FullName -Stream 'Zone.Identifier' |
        Where-Object { $_ -match '^ZoneId=[0-4]$' } | Select-Object -First 1
}

[pscustomobject][ordered]@{
    '实际文件' = $binary.FullName
    '文件版本' = $binary.VersionInfo.FileVersion
    'SHA-256' = $hash
    '发布清单版本' = $manifest.version
    '与发布清单一致' = ($hash -eq $manifest.sha256 -and $binary.Length -eq $manifest.size)
    '签名状态' = $signature.Status.ToString()
    '证书发布者' = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { '无' }
    '下载来源标记' = if ($zone) { $zone } elseif ($zoneStream) { '存在，ZoneId 无法识别' }
        elseif ($streams) { '无' } else { '无法读取文件数据流' }
}
