[CmdletBinding()]
param([Parameter(Mandatory)][string]$Root,[switch]$Split)
$ErrorActionPreference='Stop'
$Root=(Resolve-Path -LiteralPath $Root).Path
$dir=Split-Path -Parent $Root
$all=Import-Csv -LiteralPath (Join-Path $Root 'checksums.csv')
$optional='^data\\(jmanga|jm-runtime|voicevox|models)\\'
function Write-EtherArchive([string]$archive,[array]$rows,[string]$kind){
    $temp=$archive+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try{
        $zip=[IO.Compression.ZipFile]::Open($temp,[IO.Compression.ZipArchiveMode]::Create)
        try{
            foreach($row in $rows){
                if($row.Path -match '(^|[\\/])(\.\.?|userdata|settings\.json|raw_cache|__pycache__)([\\/]|$)|[:/]|^\\'){throw '无效分发路径'}
                $path=Join-Path $Root $row.Path
                $level=if($path -match '\.(gguf|onnx|vvm|npz|zip|png|jpg|gz|woff2)$'){
                    [IO.Compression.CompressionLevel]::NoCompression
                }else{[IO.Compression.CompressionLevel]::Optimal}
                $entry=[IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$path,$row.Path.Replace('\','/'),$level)
            }
            $manifest=$zip.CreateEntry('checksums.csv')
            $stream=[IO.StreamWriter]::new($manifest.Open(),[Text.UTF8Encoding]::new($false))
            try{foreach($line in ($rows|ConvertTo-Csv)){$stream.WriteLine($line)}}finally{$stream.Dispose()}
        }finally{$zip.Dispose()}
        [IO.File]::Move($temp,$archive,$true)
        Write-Output "$kind $((Get-Item -LiteralPath $archive).Length)"
    }finally{if(Test-Path -LiteralPath $temp){Remove-Item -LiteralPath $temp}}
}
Write-EtherArchive "$Root.zip" $all '完整包'
$archives=@("$Root.zip")
if($Split){
    $updater=Join-Path $dir 'Update-Ether.ps1'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Update-Ether.ps1') -Destination $updater
    $archives+=$updater
    $modules=[ordered]@{'Core'='';'Qwen'='models';'JManga'='jmanga|jm-runtime';'Voice'='voicevox'}
    foreach($pair in $modules.GetEnumerator()){
        $path=Join-Path $dir "Ether-$($pair.Key).zip"
        if(!$pair.Value){$rows=@($all|Where-Object Path -NotMatch $optional)}
        else{
            $module="^data\\($($pair.Value))\\"
            $rows=@($all|Where-Object {$_.Path -match $module -or $_.Path -match '^(Notices\\|THIRD_PARTY_LICENSES\.txt|使用说明\.txt)'})
            if(!($rows|Where-Object Path -Match $module)){throw '缺少扩展文件'}
        }
        Write-EtherArchive $path $rows $pair.Key
        $archives+=$path
    }
}
$archives|ForEach-Object {"$((Get-FileHash -LiteralPath $_).Hash.ToLowerInvariant())  $(Split-Path $_ -Leaf)"}|Set-Content -LiteralPath (Join-Path $dir SHA256SUMS) -Encoding ascii
