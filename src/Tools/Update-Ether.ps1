#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallDirectory,[string]$SourceDirectory=$PSScriptRoot)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root=(Resolve-Path -LiteralPath $InstallDirectory).Path
$zip=Join-Path $SourceDirectory 'Ether-Core.zip'
function Assert-EtherStopped {
    if(Get-Process -Name Ether -ErrorAction SilentlyContinue | Where-Object {$_.Path -eq (Join-Path $root 'Ether.exe')}){
        throw '请从托盘退出以太后再升级。'
    }
}
function Assert-EtherPath([string]$relative){
    if(!$relative -or $relative -match '(^|\\)(userdata|\.{1,2}|settings\.json|storage\.location)(\\|$)|^\\|[:/]'){throw '无效路径'}
    $p=$root
    foreach($part in $relative.Split('\')){
        $p=Join-Path $p $part
        if((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw '目录链接，已停止'}
    }
}
if(!(Test-Path -LiteralPath "$root\Ether.exe") -or !(Test-Path -LiteralPath "$root\checksums.csv")){throw '请选择含原始清单的以太目录'}
if((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint){throw '不支持链接目录'}
Assert-EtherStopped
Assert-EtherPath 'checksums.csv'
$sha=(Get-FileHash -LiteralPath $zip).Hash
if(!(Get-Content -LiteralPath (Join-Path $SourceDirectory 'SHA256SUMS') | Where-Object {$_ -eq "$sha  Ether-Core.zip"})){throw '基础包摘要不符'}
$work=Join-Path $root ('.upgrade-'+[Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$archive=[IO.Compression.ZipFile]::OpenRead($zip)
$todo=[Collections.Generic.List[object]]::new()
$done=[Collections.Generic.List[object]]::new()
$keep=$false
try{
    $old=@{}
    foreach($row in Import-Csv -LiteralPath "$root\checksums.csv" -Encoding UTF8){$old[$row.Path]=$row.Hash}
    $reader=[IO.StreamReader]::new($archive.GetEntry('checksums.csv').Open())
    try{$items=$reader.ReadToEnd()|ConvertFrom-Csv}finally{$reader.Dispose()}
    if(!($items|Where-Object Path -eq 'Ether.exe') -or !($items|Where-Object Path -eq 'Ether.dll')){throw '缺少主程序'}
    foreach($row in $items){
        $key=$row.Path
        if($key -eq 'storage.location' -or $key -like 'data\user_dicts\*'){continue}
        Assert-EtherPath $key
        $target=Join-Path $root $key
        $prior=$old[$key]
        $old[$key]=$row.Hash
        if([IO.File]::Exists($target)){
            $actual=(Get-FileHash -LiteralPath $target).Hash
            if($actual -eq $row.Hash){continue}
            if($prior -ne $actual){throw "存在本地修改，已停止升级 $key"}
        }
        $file=Join-Path $work "$($todo.Count).new"
        $entry=$archive.GetEntry($key.Replace('\','/'))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$file)
        if((Get-FileHash -LiteralPath $file).Hash -ne $row.Hash){throw "文件校验失败 $key"}
        $todo.Add(@{Target=$target;File=$file;Backup=$file+'.old'})
    }
    $map=Join-Path $work 'manifest.new'
    # Windows PowerShell 5.1 默认写入类型标题。新版 PowerShell 默认省略该标题。
    $csvOptions=@{LiteralPath=$map;Encoding='UTF8'}
    if($PSVersionTable.PSVersion.Major -lt 6){$csvOptions['NoTypeInformation']=$true}
    $old.GetEnumerator()|Sort-Object Key|ForEach-Object {[pscustomobject]@{Path=$_.Key;Hash=$_.Value}}|Export-Csv @csvOptions
    $todo.Add(@{Target=(Join-Path $root 'checksums.csv');File=$map;Backup=$map+'.old'})
    Assert-EtherStopped
    foreach($item in $todo){
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($item.Target))
        if([IO.File]::Exists($item.Target)){[IO.File]::Replace($item.File,$item.Target,$item.Backup)}
        else{[IO.File]::Move($item.File,$item.Target)}
        $done.Add($item)
    }
    Write-Output "已更新 $($done.Count) 个文件，保留用户资料、词库、扩展与存储位置。"
}catch{
    $done.Reverse()
    foreach($item in $done){
        try{
            if([IO.File]::Exists($item.Backup)){[IO.File]::Replace($item.Backup,$item.Target,$item.File)}
            else{[IO.File]::Move($item.Target,$item.File)}
        }catch{$keep=$true}
    }
    if($keep){throw "回滚未完成，已保留恢复文件 $work"}
    throw
}finally{
    $archive.Dispose()
    if(!$keep -and (Split-Path -Parent $work) -eq $root -and (Split-Path -Leaf $work) -match '^\.upgrade-[a-f0-9]{32}$'){
        foreach($file in Get-ChildItem -LiteralPath $work -File){
            if($file.Name -match '^(\d+|manifest)\.new(\.old)?$'){Remove-Item -LiteralPath $file.FullName -Force}
        }
        if(!(Get-ChildItem -LiteralPath $work -Force)){[IO.Directory]::Delete($work)}
    }
}
