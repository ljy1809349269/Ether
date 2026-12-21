[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot ("bin/packages/Ether-win-x64-" + (Get-Date -Format yyyyMMdd-HHmmss))),
    [ValidateSet('Lite','Standard','Pro')][string]$Edition='Pro',
    [switch]$LearningVoice,
    [switch]$SkipManga,
    [switch]$CheckResources,
    [switch]$Split,
    [switch]$Zip
)
$ErrorActionPreference = 'Stop'
if($Split -and (!$Zip -or $Edition -ne 'Pro' -or !$LearningVoice -or $SkipManga)){throw '分包使用 -Edition Pro -LearningVoice -Zip -Split'}
if($SkipManga -and $Edition -ne 'Pro'){throw '-SkipManga 仅适用于 Pro'}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (!$CheckResources -and (Test-Path -LiteralPath $OutputDirectory)) { throw "目标已存在，请使用新目录 $OutputDirectory" }
$catalog=Get-Content -LiteralPath "$PSScriptRoot/Resources/catalog.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$data = Join-Path $PSScriptRoot 'data'
$modules=@('dictionary','ocr','tts','user_dicts','engine')
if($LearningVoice){$modules+='voicevox'}
if($Edition -eq 'Pro' -and !$SkipManga){$modules+=@('jm-runtime','jmanga')}
$files=@(Import-Csv -LiteralPath "$PSScriptRoot/Resources/offline-files.tsv" -Delimiter ([char]9) -Encoding UTF8 |
    Where-Object { $_.Module -in $modules })
foreach($module in $modules){
    if(!($files | Where-Object Module -eq $module)){throw "清单中缺少模块 $module"}
}
if($Edition -ne 'Lite'){
    $entry=@($catalog.Models | Where-Object Edition -eq $Edition)
    if($entry.Count -ne 1 -or $entry[0].File -notmatch '^[^\\/:]+\.gguf$'){throw "无效的发行版本 $Edition"}
    $files+=[pscustomobject]@{Module='models';Path="models/$($entry[0].File)";Bytes=$null;Sha256=$entry[0].Sha256}
}
$expected=@{}
foreach($file in $files){
    $path=$file.Path
    if($path -notmatch '^[^\\:]+$' -or $path -match '(^/|(^|/)\.{0,2}(/|$)|(^|/)(userdata|raw_cache|__pycache__|settings\.json|tts_cache)(/|$)|\.(pyc|dpapi)$)' -or
       $file.Sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $expected.ContainsKey($path)){throw "无效资源 $path"}
    if($file.Module -eq 'dictionary'){
        if($path -notin 'dict.sqlite','examples.sqlite'){throw "未知词典 $path"}
    } elseif(!$path.StartsWith($file.Module+'/')){throw "模块路径错误 $path"}
    $source=Get-Item -LiteralPath (Join-Path $data $path)
    for($parent=$source.Directory;$parent -and $parent.FullName.StartsWith($data,[StringComparison]::OrdinalIgnoreCase);$parent=$parent.Parent){
        if($parent.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "资源目录包含链接 $path"}
    }
    if($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ($null -ne $file.Bytes -and $source.Length -ne [long]$file.Bytes)){throw "资源大小或类型错误 $path"}
    $expected[$path]=$file.Sha256
    if($CheckResources -and (Get-FileHash -LiteralPath $source.FullName).Hash -ne $file.Sha256){throw "资源校验失败 $path"}
}
if($CheckResources){Write-Output "已验证 $($expected.Count) 个资源文件 · $($modules -join ' / ')";return}
$sdk=Join-Path $PSScriptRoot '../.sdk10/dotnet.exe'
if(!(Test-Path -LiteralPath $sdk)){$sdk='dotnet'}
& $sdk publish -warnaserror -p:NuGetAudit=true -p:DebugType=None (Join-Path $PSScriptRoot 'Ether.csproj') -c Release -r win-x64 --self-contained true -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw '发布失败' }
$target = Join-Path $OutputDirectory 'data'
foreach($file in $files){
    $to=Join-Path $target $file.Path
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
    [IO.File]::Copy((Join-Path $data $file.Path),$to,$false)
}
Set-Content "$OutputDirectory/storage.location" 'portable' -Encoding ASCII
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Bridges') -Destination $OutputDirectory -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Notices') -Destination $OutputDirectory -Recurse
@"
以太 Ether 第三方组件和数据
日语学习扩展（选装） VOICEVOX:四国めたん / VOICEVOX:玄野武宏。使用须遵守 data/voicevox/使用说明.txt、TERMS.txt、VVM.md 及相应角色条款。
词典数据经过字段清洗、格式转换和 SQLite 索引构建。对应的共享许可仍适用于派生词典。
Jitendex-ZH / Jitendex © Stephen Kraus，CC BY-SA 4.0。上游署名见 Notices/Jitendex-ZH-NOTICE.md
https://github.com/greyindex/jitendex-yomitan-zh
JMdict © Electronic Dictionary Research and Development Group，使用条款见 https://www.edrdg.org/edrdg/licence.html
ECDICT © skywind3000，MIT，见 Notices/ECDICT-LICENSE.txt
CC-CEDICT 项目贡献者，CC BY-SA 4.0 https://www.mdbg.net/chinese/dictionary?page=cedict
https://creativecommons.org/licenses/by-sa/4.0/
Open JTalk 1.11 (UTF-8 x64) / HTS Engine 1.10 / NAIST-JDIC，许可见 data/tts/LICENSE* 和 copyright
https://github.com/n-soukun/openjtalk.exe/tree/v1.11-2025.11.05
Mei normal © Nagoya Institute of Technology, MMDAgent，CC BY 3.0，见 data/tts/LICENSE_mei_normal.htsvoice
Manga OCR / ONNX Community，见 Notices/MangaOCR.md
RapidOcrNet / RapidOCR / PaddleOCR，Apache-2.0，见 Notices/Apache-2.0.txt
https://github.com/BobLd/RapidOcrNet
https://github.com/RapidAI/RapidOCR
https://github.com/PaddlePaddle/PaddleOCR
游戏字幕识别使用 RapidAI/RapidOCR v3.10.0 的 ch_PP-OCRv5_rec_mobile 与 PaddleOCR ppocrv5_dict。
https://www.modelscope.cn/models/RapidAI/RapidOCR
例句作者与原句编号收录于 examples.sqlite，见 Notices/Tatoeba-NOTICE.md。
Pro 含 JMangaTranslator-Fast v1 © 2026 muscgab，https://huggingface.co/muscgab/JMangaTranslator-Fast ，代码 MIT，未修改权重 CC BY-NC-SA 4.0，仅限非商业用途。见 data/jm-runtime/LICENSE-weights.md。
llama.cpp b13171 (MIT) 见 Notices/llama-LICENSE，OpenMP 见 data/engine/LICENSE-LLVM-OpenMP。
Standard / Pro 分别使用 Qwen Team 的 Qwen3.5 2B / 4B，Unsloth GGUF Q4_K_M 量化版，Apache-2.0 见 Notices/Qwen-LICENSE。
https://huggingface.co/unsloth/Qwen3.5-2B-GGUF
https://huggingface.co/unsloth/Qwen3.5-4B-GGUF
.NET / Microsoft.Data.Sqlite / ONNX Runtime / SkiaSharp，MIT。SQLite 为公有领域软件。
"@ | Set-Content -LiteralPath "$OutputDirectory/THIRD_PARTY_LICENSES.txt" -Encoding UTF8
$version = [System.Reflection.AssemblyName]::GetAssemblyName((Join-Path $OutputDirectory 'Ether.dll')).Version.ToString(3)
@"
以太 Ether $version · Windows x64

开始使用
解压整个文件夹到可写位置，运行 Ether.exe，无需另外安装 .NET。首次打开按向导选择翻译方式。
顶部切换「翻译」「游戏字幕」「阅读」，切换会保留输入。底部可查历史、管理生词或进入设置。
最小化保留任务栏图标。默认点 × 收进托盘，再次打开以太即可恢复。可在「设置 → 通用」修改关闭行为。
完全退出请使用托盘右键菜单的「退出以太 Ether」或设置页的「退出程序」。

翻译
输入或粘贴文字，回车提交。选中文字按 Alt+Q 翻译，关闭自动划词后仍可手动使用。
Alt+S 截图翻译。小字可先放大原窗口再框选。按 Esc 取消，或在浮窗重新框选。
点击词块查看读音与释义，星标收藏。历史和生词支持搜索，Esc 先清除搜索内容。
「设置 → 快捷键」可修改、清除或恢复按键。本文说明使用默认按键。

游戏字幕
切回游戏按 Alt+M 框选对白区，再按一次停止。也可以从「游戏字幕」开始，查看状态、调整方向或暂停。
实时模式跟随对白变化，稳定模式等文字停稳，手动模式点「翻译当前句」或按 Alt+T。
锁定单个窗口后字幕区跟随移动和缩放。切换游戏布局后请重新框选。若窗口被遮挡，请先回到游戏。
监控框菜单可调整鼠标穿透、归位字幕条、回看最近五句。低对比度字幕可在设置中尝试增强对比度。
内置引擎配合沉浸字幕条可改用剪贴板或原文 Hook。剪贴板输入仅本次有效，启动前请确认不含敏感信息。
原文读取支持部分 Windows 标准控件和可选游戏脚本，详见 Bridges/README.md。独占全屏和受保护窗口可能无法捕获。

阅读与朗读
Alt+R 打开阅读器，Alt+O 打开文本或图片。用 PgUp / PgDn 翻页，点「目录与书签」查找章节或书签。
阅读页可选择记住最近打开的文件。清空列表不会删除原文件。隐私模式不记录新进度。
图片默认适应宽度。左键按顺序框选气泡，右键拖动，Alt + 滚轮缩放，点「适宽」恢复自动适配。
整页识别可能受跨格、手写和小注音影响，可重新框选。检查译文可点「待核对」或「重译」，在线重译会再次发送请求。
「设置 → 跟读」可调语速和音量。日语基础朗读无需联网或系统语音包，须保留 data/tts。中英文使用 Windows 本地语音。

模型与资料
基础包含离线词典、OCR、基础朗读和在线接口。完整包另含 Qwen 4B、JManga 和学习语音。
「设置 → 模型 → 离线资源 → 导入扩展包」直接选配套 ZIP，无需解压。翻译模型导入后可点「立即使用」，学习语音导入后须重启。
本地整句模型首次加载可能要几秒，建议预留 6 GB 可用内存。显存不足可选择 CPU。仅使用可信来源的 GGUF。
在线可选 Google Gemini、智谱或自定义 HTTPS 接口。按设置发送原文、必要上下文和相关术语，可能收费。密钥只在当前 Windows 账户加密保存。
需要离线时请选择内置引擎并关闭在线服务。隐私模式阻止在线翻译。诊断摘要只在本机保存。
默认便携模式的资料在 userdata，自定义词库放入 userdata/user_dicts。清理缓存请使用设置页。

更新与分发
升级前请完全退出以太。将同一版本的 Ether-Core.zip、SHA256SUMS 和 Update-Ether.ps1 放在一起，核对来源后在该目录运行
./Update-Ether.ps1 -InstallDirectory ./Ether-Game
将最后的目录换成实际安装目录。升级保留用户资料、扩展和存储位置。不要用完整包直接覆盖个人资料。
分发时只分享原始压缩包，请保留第三方许可及署名。JManga 权重仅限非商业用途，详见 THIRD_PARTY_LICENSES.txt。
"@ | Set-Content -LiteralPath "$OutputDirectory/使用说明.txt" -Encoding UTF8
Get-ChildItem -LiteralPath $OutputDirectory -Recurse -File | Where-Object Name -ne checksums.csv | ForEach-Object {
    $rel=$_.FullName.Substring($OutputDirectory.Length+1)
    if($rel -ne 'data\jmanga\vocab.json' -and $rel -match '(^|\\)(userdata|raw_cache|settings.json|vocab.json|tts_cache)(\\|$)'){throw "禁止打包个人数据 $rel"}
    $sha=(Get-FileHash -LiteralPath $_.FullName).Hash
    if($rel.StartsWith('data\') -and $expected[$rel.Substring(5).Replace('\','/')] -ne $sha){throw "资源校验失败 $rel"}
    [pscustomobject]@{Path=$rel;Hash=$sha}
} | Export-Csv "$OutputDirectory/checksums.csv" -Encoding UTF8
if ($Zip) {
    & (Join-Path $PSScriptRoot 'Tools/Package.ps1') -Root $OutputDirectory -Split:$Split
}
Write-Output $OutputDirectory
