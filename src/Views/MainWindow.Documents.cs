using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ether.Models;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private void InitDocuments()
    {
        _books.AddRange(_settings.RecentDocuments);
        RefreshBooks();
        AllowDrop=true;
        PreviewDragOver+=(_,e)=>{
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects=DragDropEffects.Copy;
            e.Handled=true;
        };
        PreviewDrop+=async (_,e)=>{
            if(GuideLayer.IsVisible){e.Handled=true;return;}
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length:>0 } paths) return;
            e.Handled=true;
            await OpenDocument(paths[0]);
        };
    }

    private async void OpenDocument_Click(object sender,RoutedEventArgs e)
    {
        if(_openingDocument || _inReader)return;
        var dialog=new OpenFileDialog { Filter="文本、漫画与图片|*.txt;*.md;*.png;*.jpg;*.jpeg;*.webp;*.bmp",Title="打开阅读文件" };
        if(dialog.ShowDialog(this)==true) await OpenDocument(dialog.FileName);
    }

    private bool _openingDocument;
    private bool _inReader;
    private async Task OpenDocument(string path)
    {
        if(_openingDocument || _inReader)return;
        _openingDocument=true;
        StatusBarLeftText.Text="正在打开文件…";
        try
        {
            string title=Path.GetFileName(path);
            if (Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md")
            {
                bool track=!_settings.PrivacyMode;
                var document=await Task.Run(()=>ReadingDocument.OpenText(path,track));
                OpenReader(title,document,null,path);
            }
            else
            {
                var picture=await Task.Run(()=>ReadingDocument.LoadImage(path));
                OpenReader(title,new([], ""),picture,path);
            }
        }
        catch (FileNotFoundException)
        { NotifyUser("找不到这个文件，可能已移动或改名","重新选择",()=>OpenDocument_Click(this,new RoutedEventArgs())); }
        catch (InvalidDataException ex)
        { NotifyUser(ex.Message,"重新选择",()=>OpenDocument_Click(this,new RoutedEventArgs())); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
        { NotifyUser("未能打开文件，请检查访问权限、图片格式或文本编码。","重新选择",()=>OpenDocument_Click(this,new RoutedEventArgs())); }
        finally{_openingDocument=false;}
    }

    private void PasteImage_Click(object sender,RoutedEventArgs e)
    {
        if(_openingDocument || _inReader)return;
        try
        {
            var picture=Clipboard.GetImage();
            if (picture==null) { NotifyUser("剪贴板中没有图片","打开文件",()=>OpenDocument_Click(this,new RoutedEventArgs())); return; }
            ReadingDocument.ValidateSize(picture.PixelWidth,picture.PixelHeight);
            if(!picture.IsFrozen && picture.CanFreeze)picture.Freeze();
            OpenReader("剪贴板图片",new([], ""),picture);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or NotSupportedException or InvalidDataException or ArgumentException)
        { NotifyUser("无法读取剪贴板图片，请重新复制或打开本地文件。","打开文件",()=>OpenDocument_Click(this,new RoutedEventArgs())); }
    }

    private async void ReadCurrent_Click(object sender,RoutedEventArgs e)
    {
        if(_openingDocument || _inReader)return;
        var body=MainInputBox.Text;
        if(string.IsNullOrWhiteSpace(body)){OpenDocument_Click(this,e);return;}
        _openingDocument=true;
        try
        {
            var document=await Task.Run(()=>ReadingDocument.Prepare(body,false));
            OpenReader("当前文本",document,null);
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException)
        { NotifyUser("未能打开当前文本，请缩短内容或检查格式。"); }
        finally{_openingDocument=false;}
    }

    private void OpenReader(string title,PreparedReading document,BitmapSource? image,string? path=null)
    {
        if(_inReader || _isExplicitExit || !IsVisible)return;
        if(image==null && document.Pages.Count==0)
        {
            NotifyUser("文件中没有可阅读的文字。","重新选择",()=>OpenDocument_Click(this,new RoutedEventArgs()));
            return;
        }
        var reader=new ReadingWindow(_settings,_dict,_ocr,title,document,image) { Owner=this, PickModel=PickModel };
        _inReader=true;
        StatusBarLeftText.Text="已打开 · "+title;
        try
        {
            reader.ShowDialog();
            StatusBarLeftText.Text="阅读已结束";
            if(path!=null && !_settings.PrivacyMode)
            {
                _books.RemoveAll(b=>string.Equals(b.Path,path,StringComparison.OrdinalIgnoreCase));
                _books.Insert(0,new(path,reader.CurrentPage,Math.Max(1,document.Pages.Count)));
                if(_books.Count>5)_books.RemoveRange(5,_books.Count-5);
                SaveBooks();
            }

        }
        finally{_inReader=false; _=_ocr.ReleaseWhenIdleAsync(30000);}
    }

    private readonly List<RecentDocument> _books=[];
    private void RefreshBooks()
    {
        bool hidden=_settings.PrivacyMode;
        RememberBooks.IsChecked=_settings.RememberDocuments;
        RememberBooks.IsEnabled=!hidden;
        RecentBooks.Children.Clear();
        ClearBooks.Visibility=hidden || _books.Count==0?Visibility.Collapsed:Visibility.Visible;
        RecentBooksHint.Text=hidden?"隐私模式不显示或记录最近文件。":
            _books.Count==0?"打开文件并关闭阅读器后，可从这里继续阅读。":
            _settings.RememberDocuments?"最近 5 个文件保存在这台电脑上。关闭开关将清除已保存的路径。":"只在本次使用中显示最近文件。";
        if(hidden)return;
        foreach(var book in _books)
        {
            var line=new DockPanel();
            RightText(line,book.Count>1?$"第 {book.Page} / {book.Count} 页":"打开","IosBlueBrush",12);
            var title=new TextBlock {Text=Path.GetFileName(book.Path),TextTrimming=TextTrimming.CharacterEllipsis};
            title.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimaryBrush");
            line.Children.Add(title);
            var button=new Button{Content=line,ToolTip=book.Path,Style=(Style)FindResource("SettingsRow"),Padding=new Thickness(4,9,4,9)};
            System.Windows.Automation.AutomationProperties.SetName(button,"继续阅读 "+title.Text);
            button.Click+=async (_,_)=>await OpenDocument(book.Path);
            AddDivider(RecentBooks);
            RecentBooks.Children.Add(button);
        }
    }
    private void SaveBooks()
    {
        _settings.RecentDocuments=_settings.RememberDocuments?[.._books]:[];
        if(!_settingsStorage.TrySave(_settings))StatusBarLeftText.Text="最近文件偏好未保存";
        RefreshBooks();
    }
    private void ClearBooks_Click(object sender,RoutedEventArgs e)
    {
        _books.Clear();
        StatusBarLeftText.Text="最近文件已清除，书签和进度保留";
        SaveBooks();
    }
    private void RememberBooks_Click(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi || _settings.RememberDocuments==RememberBooks.IsChecked || _settings.PrivacyMode)return;
        _settings.RememberDocuments=RememberBooks.IsChecked==true;
        SaveBooks();
    }
}
