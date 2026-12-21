using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ether.Models;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Also handle a move to a smaller monitor with the same DPI.
        const int displayChanged=0x007E,exitSizeMove=0x0232;
        if(msg is displayChanged or exitSizeMove)
            Dispatcher.InvokeAsync(FitMainToDisplay,DispatcherPriority.Loaded);
        if (msg == Win32Interop.WmHotkey)
        {
            var shortcut=_registered.FirstOrDefault(pair=>pair.Value==wParam.ToInt32()).Key;
            if(shortcut==default)return IntPtr.Zero;
            handled=true;
            if(_recording!=null){ApplyShortcut(_recording,shortcut);return IntPtr.Zero;}
            if(_isSnipDialogOpen || _inReader || GuideLayer.Visibility==Visibility.Visible)
            {
                if(_monitorWindow!=null && shortcut==_bindings[EtherShortcuts.Monitor])StopMonitorSession();
                return IntPtr.Zero;
            }
            if(shortcut==_bindings[EtherShortcuts.Selection])_ = TriggerSelectionCaptureAsync();
            else if(shortcut==_bindings[EtherShortcuts.Snip])StartSnipFlow();
            else if(shortcut==_bindings[EtherShortcuts.Monitor])ToggleMonitorFlow();
            else if(shortcut==_bindings[EtherShortcuts.TranslateCaption])RequestCurrentCaption();
        }
        else if (msg == Win32Interop.WmClipboardUpdate)
        {
            // A screenshot may leave an image-only clipboard locked while the editor opens.
            // Avoid blocking the native window procedure or requesting image conversion.
            if(!_suppressClipboardEvent && (_settings.ClipboardWatchEnabled || _monitorWindow?.DirectText==true))
                _=ReadClipboardUpdateAsync(Win32Interop.GetClipboardSequenceNumber());
        }
        return IntPtr.Zero;
    }

    private async Task ReadClipboardUpdateAsync(uint sequence)
    {
        for(int i=0;i<4;i++){
            await Task.Delay(30+i*30);
            if(_isExplicitExit || _suppressClipboardEvent || (sequence!=0 && sequence==_copiedSequence) || sequence!=Win32Interop.GetClipboardSequenceNumber())return;
            try{
                if(Clipboard.ContainsText())HandleNativeClipboardUpdate(Clipboard.GetText());
                return;
            }catch(System.Runtime.InteropServices.COMException){ }
        }
    }

    private void HandleNativeClipboardUpdate(string raw)
    {
        if (_suppressClipboardEvent || GlmSecret?.IsKeyboardFocusWithin==true || GeminiSecret?.IsKeyboardFocusWithin==true || CustomSecret?.IsKeyboardFocusWithin==true ||
           CloudKey.LooksSensitive(raw))return;
        if(_monitorWindow?.NativeText==true)return;
        if(_monitorWindow?.DirectText==true)
        {
            if(ScenePolicy.Foreground()==_monitorApp)
                AcceptGameText(raw);
            return;
        }
        if (!_settings.ClipboardWatchEnabled || _inReader || _isSnipDialogOpen || GuideLayer.Visibility==Visibility.Visible ||
            MainInputBox.IsKeyboardFocusWithin || _popupWindow is {IsVisible:true,IsPinned:true} ||
            _popupWindow?.SourceInputBox.IsKeyboardFocusWithin==true || _popupWindow?.IsRecognizing==true)
            return;

        try
        {
            var txt = raw.Trim();
            if (string.IsNullOrEmpty(txt) || txt == _lastClipboardText || txt.Length > 1200)
                return;

            _lastClipboardText = txt;
            var app = ScenePolicy.Foreground();
            SetCapturedText(txt,ScenePolicy.Resolve(_settings,InputKind.Selection,app));

            var cursor = GetCursorPixels();
            EnsurePopup(InputKind.Selection,app).ShowTextResult(txt, "剪贴板", _settings.LocalLlmPreviewEnabled, cursor.X, cursor.Y);
            StatusBarLeftText.Text = $"剪贴板自动翻译 ({DateTime.Now:HH:mm:ss})";
        }
        catch { }
    }

    private static async Task<string?> TryGetClipboardTextAsync(uint sequence)
    {
        for (int i = 0; i < 5; i++)
        {
            if(sequence!=Win32Interop.GetClipboardSequenceNumber())return null;
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch(Exception ex) when(ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException or NotSupportedException or IOException){ await Task.Delay(25); }
        }
        return null;
    }

    private static uint _copiedSequence;
    internal static bool TrySetClipboardText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            _copiedSequence=Win32Interop.GetClipboardSequenceNumber();
            return true;
        }
        catch(System.Runtime.InteropServices.COMException){return false;}
    }

    private bool _selectionHotkeyPending;
    private nint _selectionTarget;

    private void ReportSelectionError(SelectionCaptureOutcome outcome, bool notify)
    {
        StatusBarLeftText.Text = outcome.Error ?? "读取选区失败，请重试。";
        if (!notify)return;
        if(IsVisible && WindowState!=WindowState.Minimized)
            NotifyUser(StatusBarLeftText.Text,"截图翻译",StartSnipFlow);
        else _trayService?.ShowBalloon("以太 Ether · 划词", StatusBarLeftText.Text);
    }

    private async Task HandleMouseSelectionGestureAsync(int physX, int physY)
    {
        if (_isCapturingSelection || _isSnipDialogOpen || _inReader || GuideLayer.Visibility==Visibility.Visible || !_settings.MouseSelectionEnabled)
            return;

        if(ScreenCaptureService.CaptureOverlay())return;
        _selectionPill?.Dismiss();
        var app = ScenePolicy.Foreground();
        _selectionTarget = Win32Interop.GetForegroundWindow();
        _isCapturingSelection = true;
        _suppressClipboardEvent = true;
        try
        {
            var outcome = await SelectionCaptureService.CaptureSelectionAsync(
                fromHotkey: false,
                TryGetClipboardTextAsync);
            if(_isSnipDialogOpen || _inReader || _isExplicitExit || !_settings.MouseSelectionEnabled)return;

            if (string.IsNullOrWhiteSpace(outcome.Text))
            {
                ReportSelectionError(outcome, _selectionHotkeyPending);
                return;
            }

            var text = outcome.Text.Trim();
            var anchorPixels = new Point(physX, physY);

            if (_settings.MouseSelectionDirectPopup || _selectionHotkeyPending)
            {
                SetCapturedText(text,ScenePolicy.Resolve(_settings,InputKind.Selection,app));
                EnsurePopup(InputKind.Selection,app).ShowTextResult(
                    text,
                    "划词",
                    _settings.LocalLlmPreviewEnabled,
                    anchorPixels.X,
                    anchorPixels.Y);
                StatusBarLeftText.Text = $"已直接弹出划词释义（{text.Length} 字）";
                if(!_settings.AutoReadTranslated)TriggerAutoReadIfEnabled(text);
            }
            else
            {
                EnsureSelectionPill().ShowNear(anchorPixels.X, anchorPixels.Y, text, (captured, pixelX, pixelY) =>
                {
                    SetCapturedText(captured,ScenePolicy.Resolve(_settings,InputKind.Selection,app));
                    EnsurePopup(InputKind.Selection,app).ShowTextResult(
                        captured,
                        "划词",
                        _settings.LocalLlmPreviewEnabled,
                        pixelX,
                        pixelY);
                    StatusBarLeftText.Text = $"已弹出划词浮窗（{captured.Length} 字）";
                    if(!_settings.AutoReadTranslated)TriggerAutoReadIfEnabled(captured);
                });
                StatusBarLeftText.Text = $"已捕获选中文本（{text.Length} 字）· 点击悬浮球查看译文";
            }
        }
        finally
        {
            _suppressClipboardEvent = false;
            _selectionHotkeyPending = false;
            _isCapturingSelection = false;
        }
    }

    private async Task TriggerSelectionCaptureAsync()
    {
        if (_isCapturingSelection)
        {
            if (_selectionTarget == Win32Interop.GetForegroundWindow()) _selectionHotkeyPending = true;
            return;
        }
        var app = ScenePolicy.Foreground();
        _selectionTarget = Win32Interop.GetForegroundWindow();
        _isCapturingSelection = true;
        _suppressClipboardEvent = true;
        _selectionPill?.Dismiss();

        try
        {
            var outcome = await SelectionCaptureService.CaptureSelectionAsync(
                fromHotkey: true,
                TryGetClipboardTextAsync);

            if(_isSnipDialogOpen || _inReader || _isExplicitExit)return;
            var cursorPixels = GetCursorPixels();
            if (string.IsNullOrWhiteSpace(outcome.Text))
            {
                ReportSelectionError(outcome, true);
            }
            else
            {
                var displayText = outcome.Text.Trim();
                SetCapturedText(displayText,ScenePolicy.Resolve(_settings,InputKind.Selection,app));
                EnsurePopup(InputKind.Selection,app).ShowTextResult(
                    displayText,
                    "划词",
                    _settings.LocalLlmPreviewEnabled,
                    cursorPixels.X,
                    cursorPixels.Y);
                StatusBarLeftText.Text = $"已弹出划词浮窗（{displayText.Length} 字）";
                if(!_settings.AutoReadTranslated)TriggerAutoReadIfEnabled(displayText);
            }
        }
        finally
        {
            _suppressClipboardEvent = false;
            _selectionHotkeyPending = false;
            _isCapturingSelection = false;
        }
    }
}
