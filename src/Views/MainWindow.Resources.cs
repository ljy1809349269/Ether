using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Ether.Services;
using Ether.Models;

namespace Ether.Views;

public partial class MainWindow
{
    private CancellationTokenSource? _resourceCheck;

    private async void ExportDiagnostic_Click(object sender,RoutedEventArgs e)
    {
        var picker=new Microsoft.Win32.SaveFileDialog{Title="只在本机保存诊断摘要",Filter="文本|*.txt",FileName="Ether-diagnostics.txt"};
        if(picker.ShowDialog(this)!=true)return;
        try
        {
            var summary=await DiagnosticSummary.CreateAsync();
            await System.IO.File.WriteAllTextAsync(picker.FileName,summary);
            StatusBarLeftText.Text="诊断摘要已保存在本机，未上传";
        }
        catch(Exception ex) when(ex is System.IO.IOException or UnauthorizedAccessException)
        { StatusBarLeftText.Text="无法保存诊断摘要，请选择可写文件夹"; }
    }

    private static void AddDivider(Panel panel)
    {
        if(panel.Children.Count==0)return;
        var line=new Border{Height=1,Margin=new Thickness(10,0,10,0)};
        line.SetResourceReference(Border.BackgroundProperty,"IosHairlineBrush");
        panel.Children.Add(line);
    }

    private static void RightText(DockPanel panel,string value,string brush,double size,double gap=0)
    {
        var text=new TextBlock{Text=value,VerticalAlignment=VerticalAlignment.Center,FontSize=size,
            Margin=new Thickness(4,0,gap,0),TextTrimming=TextTrimming.CharacterEllipsis};
        text.SetResourceReference(TextBlock.ForegroundProperty,brush);
        DockPanel.SetDock(text,Dock.Right);
        panel.Children.Add(text);
    }

    private CancellationTokenSource? _expansion;
    private async void InstallExpansion_Click(object sender,RoutedEventArgs e)
    {
        if(_expansion!=null){_expansion.Cancel();return;}
        if(_resourceCheck!=null || _installation!=null)return;
        var picker=new Microsoft.Win32.OpenFileDialog{Title="选择以太 Qwen、JManga 或学习语音扩展",Filter="以太扩展|*.zip"};
        if(picker.ShowDialog(this)!=true)return;
        await InstallExpansionAsync(picker.FileName);
    }

    private async Task InstallExpansionAsync(string archive)
    {
        UseExpansion.Visibility=Visibility.Collapsed;
        using var source=new CancellationTokenSource();
        _expansion=source;
        InstallExpansion.Content="取消安装";
        InstallModel.IsEnabled=VerifyResources.IsEnabled=MangaPack.IsEnabled=false;
        string result="";
        try
        {
            var progress=new Progress<int>(p=>{if(_expansion==source)ResourceSummary.Text=$"校验并安装 · {p}%";});
            result=await Task.Run(()=>ExpansionPack.Install(archive,AppPaths.DataDir,source.Token,progress));
            ModelRouter.Invalidate();
            ListModels();
        }
        catch(OperationCanceledException){ResourceSummary.Text="已取消安装";}
        catch(Exception ex){ResourceSummary.Text="未安装";ResourceHint.Text=ex.Message;}
        finally
        {
            _expansion=null;
            InstallExpansion.Content="导入扩展包…";
            InstallModel.IsEnabled=VerifyResources.IsEnabled=MangaPack.IsEnabled=true;
            if(_exitAfterInstall)ExitApplication();
        }
        if(result.Length==0 || _isExplicitExit || _exitAfterInstall)return;
        await InspectResources(false);
        UseExpansion.Tag=result;
        UseExpansion.Visibility=result=="voicevox"?Visibility.Collapsed:Visibility.Visible;
        ResourceHint.Text=result=="voicevox"?"语音已安装，重启后可在跟读设置中选择。":
            result=="jmanga"?"已安装日译中模型。立即使用会切换到本地服务并为日语内容选择 JManga。":
            "已安装通用模型。立即使用会切换到本地服务并将 Qwen 设为默认模型。";
        StatusBarLeftText.Text=ResourceHint.Text;
    }

    private void ShowResourceCenter()
    {
        SettingsView.UpdateLayout();
        if(ResourcePanel.Visibility!=Visibility.Visible)ToggleResources(ResourceHeader,new RoutedEventArgs());
        ResourcePanel.UpdateLayout();
        InstallExpansion.BringIntoView();
    }

    private void UseExpansion_Click(object sender,RoutedEventArgs e)
    {
        bool manga=Equals(UseExpansion.Tag,"jmanga");
        var model=ResourceCatalog.Current.Models.Single(m=>m.Edition=="Pro");
        var installed=ModelLibrary.Relative(model.File);
        if(manga?!ModelRouter.Installed:!System.IO.File.Exists(LocalEngine.Library.Resolve(installed)))
        {
            ResourceHint.Text="找不到刚安装的模型，请重新校验资源。";
            return;
        }
        if(manga)
        {
            foreach(var (id,_) in ModelRouter.Slots)
                if(id!="other")_settings.ModelRoutes[id]=ModelRouter.Manga;
        }
        else _settings.ModelPath=installed;
        SetOfflineService(true);
        UseExpansion.Visibility=Visibility.Collapsed;
        ResourceHint.Text=manga?"日语内容已使用 JManga。":"通用模型已设为 Qwen，保留已有分项选择。";
        ListModels();
        SwitchNavTab(0);
        StatusBarLeftText.Text=ResourceHint.Text;
    }

    private async void ToggleResources(object sender,RoutedEventArgs e)
    {
        bool expand=ResourcePanel.Visibility!=Visibility.Visible;
        ResourcePanel.Visibility=expand?Visibility.Visible:Visibility.Collapsed;
        ResourceChevron.RenderTransform=new System.Windows.Media.RotateTransform(expand?90:0);
        if(!expand || _expansion!=null || _resourceCheck!=null || _installation!=null)return;
        if(Appearance.MotionEnabled)
            ResourcePanel.BeginAnimation(OpacityProperty,new DoubleAnimation(.65,1,TimeSpan.FromMilliseconds(120)){FillBehavior=FillBehavior.Stop});
        await InspectResources(false);
        if(ResourcePanel.IsVisible && _resourceCheck==null)ResourcePanel.BringIntoView();
    }

    private async void VerifyResourcesClick(object sender,RoutedEventArgs e)
    {
        if(_resourceCheck!=null){_resourceCheck.Cancel();return;}
        if(_expansion!=null || _installation!=null)return;
        await InspectResources(true);
    }

    private async Task InspectResources(bool verify)
    {
        _resourceCheck?.Cancel();
        using var source=new CancellationTokenSource();
        _resourceCheck=source;
        ResourceSummary.Text=verify?"校验中":"正在检查";
        VerifyResources.Content="取消";
        InstallModel.IsEnabled=InstallExpansion.IsEnabled=MangaPack.IsEnabled=false;
        ResourceHint.Text=verify?"正在核对本地文件的 SHA-256…":"正在检查文件大小…";
        var progress=new Progress<int>(p=>
        {
            if(_resourceCheck==source && verify)ResourceSummary.Text=$"校验中 · {p}%";
        });
        try
        {
            var results=await Task.Run(()=>OfflineModules.InspectAsync(AppPaths.DataDir,verify,source.Token,progress,includeModels:true));
            source.Token.ThrowIfCancellationRequested();
            if(_resourceCheck==source)RenderResources(results);
        }
        catch(OperationCanceledException)
        {
            if(_resourceCheck==source){ResourceSummary.Text="已取消";ResourceHint.Text="本次检查已取消。";}
        }
        catch(Exception)
        {
            if(_resourceCheck==source){ResourceSummary.Text="检查失败";ResourceHint.Text="请确认程序可以读取离线资源目录。";}
        }
        finally
        {
            if(_resourceCheck==source)
            {
                _resourceCheck=null;
                VerifyResources.Content="校验完整性";
                InstallModel.IsEnabled=InstallExpansion.IsEnabled=MangaPack.IsEnabled=true;
            }
        }
    }

    private void RenderResources(List<OfflineModules.Status> results)
    {
        static string Size(long size)=>size>=1073741824?$"{size/1073741824d:0.00} GiB":$"{size/1048576d:0.#} MiB";
        if(ResourcePanel.Visibility==Visibility.Visible)ResourceChevron.RenderTransform=new System.Windows.Media.RotateTransform(90);
        ResourceRows.Children.Clear();
        foreach(var item in results)
        {
            AddDivider(ResourceRows);
            var row=new DockPanel{Margin=new Thickness(10,8,10,8)};
            RightText(row,item.Label,item.Ready && item.Known?"IosGreenBrush":item.Absent || !item.Known?"TextSecondaryBrush":"IosRedBrush",12);
            if(!item.Absent)RightText(row,Size(item.Bytes),"TextSecondaryBrush",12,8);
            var title=new TextBlock{Text=item.Module.Title,FontSize=12.5,TextWrapping=TextWrapping.Wrap};
            title.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimaryBrush");
            row.Children.Add(title);
            ResourceRows.Children.Add(row);
        }
        int failed=results.Count(x=>!x.Ready && !x.Absent);
        bool missingRuntime=results.Any(x=>x.Module.Id=="jm-runtime" && !x.Ready) && results.Any(x=>x.Module.Id=="jmanga" && x.Ready);
        var label=failed>0?$"{failed} 项异常":missingRuntime?"缺运行库":results.All(x=>x.Verified)?"校验通过":results.Any(x=>x.Verified)?"已校验收录项":"已检查";
        ResourceSummary.Text=label+" · "+Size(results.Sum(x=>x.Bytes));
        ResourceHint.Text=(failed>0 || missingRuntime?"请从完整发行包恢复异常模块。":"模型和学习语音可选。")+"不计用户词库、外部引用和缓存。"+
            (results.Any(x=>!x.Known)?"未收录的模型只统计大小。":"");;
    }
}
