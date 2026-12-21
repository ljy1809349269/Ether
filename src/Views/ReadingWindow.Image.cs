using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class ReadingWindow
{
    private bool _bubbles;
    private bool _fitImage = true;

    private void ImageViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_fitImage && e.ViewportWidthChange != 0) FitToWidth();
    }

    private void FitImage_Click(object sender, RoutedEventArgs e) => FitToWidth();

    private void FitToWidth()
    {
        if (_image == null || ImageScroll.ViewportWidth <= 2) return;
        double pageY = ImageScroll.VerticalOffset / _zoom;
        // Leave a small rounding allowance at non-integral monitor scales.
        if (!SetZoom((ImageScroll.ViewportWidth - 2) / _image.PixelWidth, fit: true)) return;
        ImageScroll.ScrollToHorizontalOffset(0);
        ImageScroll.ScrollToVerticalOffset(pageY * _zoom);
    }

    private bool SetZoom(double scale, bool fit = false)
    {
        if (_image == null || _box != null || _pan != null || !double.IsFinite(scale) || scale <= 0) return false;
        _fitImage = fit;
        _zoom = Math.Clamp(scale, .001, 6);
        Picture.Width = _image.PixelWidth * _zoom;
        Picture.Height = _image.PixelHeight * _zoom;
        FitImage.Content = $"适宽 · {Math.Max(1, Math.Round(_zoom * 100))}%";
        Selection.Visibility = Visibility.Collapsed;
        return true;
    }

    private void ZoomAtCenter(double factor)
    {
        double x = ImageScroll.ViewportWidth / 2, y = ImageScroll.ViewportHeight / 2;
        var center = new Point((x + ImageScroll.HorizontalOffset) / _zoom, (y + ImageScroll.VerticalOffset) / _zoom);
        if (!SetZoom(_zoom * factor)) return;
        ImageScroll.ScrollToHorizontalOffset(center.X * _zoom - x);
        ImageScroll.ScrollToVerticalOffset(center.Y * _zoom - y);
    }

    private void Smaller_Click(object sender, RoutedEventArgs e) => ZoomAtCenter(1 / 1.2);
    private void Larger_Click(object sender, RoutedEventArgs e) => ZoomAtCenter(1.2);
    private void ZoomWheel(object sender,MouseWheelEventArgs e)
    {
        if(_settings.PictureWheel=="关闭" || Keyboard.Modifiers!=(_settings.PictureWheel=="Shift"?ModifierKeys.Shift:ModifierKeys.Alt))return;
        e.Handled=true;
        var p=e.GetPosition(ImageScroll);
        var q=e.GetPosition(Picture);
        var old=_zoom;
        if(!SetZoom(old*(e.Delta>0?1.2:1/1.2)))return;
        Picture.UpdateLayout();
        ImageScroll.ScrollToHorizontalOffset(q.X*_zoom/old-p.X);
        ImageScroll.ScrollToVerticalOffset(q.Y*_zoom/old-p.Y);
    }
    private void PanStart(object sender,MouseButtonEventArgs e)
    {
        if(_box!=null)return;
        _pan=e.GetPosition(ImageScroll);
        _offset=new Point(ImageScroll.HorizontalOffset,ImageScroll.VerticalOffset);
        if(!ImageScroll.CaptureMouse()){_pan=null;return;}
        e.Handled=true;
    }
    private void PanMove(object sender,MouseEventArgs e)
    {
        if(_pan is not Point start || e.RightButton!=MouseButtonState.Pressed)return;
        var pos=_offset+(start-e.GetPosition(ImageScroll));
        ImageScroll.ScrollToHorizontalOffset(pos.X);
        ImageScroll.ScrollToVerticalOffset(pos.Y);
    }
    private void PanEnd(object sender,MouseButtonEventArgs e)
    {
        _pan=null;
        ImageScroll.ReleaseMouseCapture();
    }
    private void BoxStart(object sender,MouseButtonEventArgs e)
    {
        if(_pan!=null)return;
        _box=e.GetPosition(Picture);
        if(!Picture.CaptureMouse()){_box=null;return;}
        Selection.Visibility=Visibility.Collapsed;
    }
    private void BoxMove(object sender,MouseEventArgs e)
    {
        if(_box is not Point start || e.LeftButton!=MouseButtonState.Pressed)return;
        var rect=new Rect(start,e.GetPosition(Picture));
        Canvas.SetLeft(Selection,rect.Left);
        Canvas.SetTop(Selection,rect.Top);
        Selection.Width=rect.Width;
        Selection.Height=rect.Height;
        Selection.Visibility=Visibility.Visible;
    }
    private async void BoxEnd(object sender,MouseButtonEventArgs e)
    {
        if(_box is not Point start || _image==null)return;
        _box=null;
        Picture.ReleaseMouseCapture();
        var rect=ReadingDocument.Crop(new Rect(start,e.GetPosition(Picture)),Picture.Width,Picture.Height,_image.PixelWidth,_image.PixelHeight);
        if(rect.IsEmpty){Selection.Visibility=Visibility.Collapsed;return;}
        await QueueBox(rect);
    }

    // Serialize bubble OCR and translation in reading order. A reset invalidates the entire queue.
    private Task _boxTail=Task.CompletedTask;
    private int _boxGeneration,_pendingBoxes;
    private void DiscardBoxes()
    {
        ++_boxGeneration;
        _boxTail=Task.CompletedTask;
        _pendingBoxes=0;
        UpdateActions();
    }
    private Task QueueBox(Int32Rect rect)
    {
        int generation=_boxGeneration;
        bool vertical=VerticalText.IsChecked==true;
        var previous=_boxTail;
        _pendingBoxes++;
        UpdateActions();
        if(_pendingBoxes>1)Status.Text=$"已排队 · 还有 {_pendingBoxes} 个气泡";
        return _boxTail=ProcessBox();

        async Task ProcessBox()
        {
            try
            {
                await previous;
                if(generation==_boxGeneration)await Recognize(rect,false,vertical);
            }
            finally
            {
                if(generation==_boxGeneration){_pendingBoxes--;UpdateActions();}
            }
        }
    }
    private void ClearPages()
    {
        _pages.Clear();
        _translations.Clear();
        UpdateReviews();
        _context.Clear();
        _state.Index=0;
        _language=null;
        TranslationLabel.Content="等待识别";
        UpdateActions();
        Original.Clear();
        Translated.Clear();
    }
    private void ClearBubbles_Click(object sender,RoutedEventArgs e)
    {
        StopWork();
        ClearPages();
        Selection.Visibility=Visibility.Collapsed;
        Status.Text="请按阅读顺序框选气泡";
    }
    private async void WholeImage_Click(object sender,RoutedEventArgs e)
    {
        if(_image!=null) await Recognize(new Int32Rect(0,0,_image.PixelWidth,_image.PixelHeight),true);
    }
    private async Task Recognize(Int32Rect rect,bool whole,bool? direction=null)
    {
        var token=Start(keepBoxes:!whole);
        if(whole) Selection.Visibility=Visibility.Collapsed;
        Status.Text="正在离线识别…";
        try
        {
            var image=_image!;
            bool vertical=direction??(VerticalText.IsChecked==true);
            var language=_settings.OcrLanguage;
            bool enhance=_settings.EnhanceOcrContrast,ruby=vertical||_settings.FilterMangaRuby;
            OcrRecognitionOutcome result;
            using(var sk=image.IsFrozen
                ? await Task.Run(()=>ReadingDocument.OcrCrop(image,rect),token)
                : ReadingDocument.OcrCrop(image,rect))
            {
                token.ThrowIfCancellationRequested();
                result=await _ocr.RecognizeAsync(sk,vertical?OcrLayoutMode.VerticalManga:OcrLayoutMode.Horizontal,
                    language,token,enhance,ruby,!whole && vertical,whole && vertical);
            }
            if(token.IsCancellationRequested)return;
            if(!result.Success || string.IsNullOrWhiteSpace(result.Text))
            {
                Status.Text=result.ErrorMessage??"未识别出文字，请重新框选";
                return;
            }
            var pages=ReadingDocument.Split(result.Text);
            if(pages.Count==0){Status.Text="未找到可阅读的内容";return;}
            if(whole || !_bubbles) ClearPages();
            _bubbles=!whole;
            int next=_pages.Count;
            _pages.AddRange(pages);
            SetPage(next);
            await Translate(next,token);
            if(!token.IsCancellationRequested && whole && vertical && _state.Index==next)
                Status.Text="整页自动排序，错序时可按阅读顺序框选气泡 · "+Status.Text;
        }
        catch(Exception ex) { if(!token.IsCancellationRequested) Status.Text="识别失败 · "+ex.Message; }
    }
}
