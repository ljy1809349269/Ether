using System.Windows;
using System.IO;

namespace Ether.Services;

public sealed record SelectionCaptureOutcome(string? Text, bool UsedClipboard, string? Error = null);

/// <summary>
/// Global selection capture via SendInput Ctrl+C + clipboard sequence polling with backup/restore.
/// Runs on the caller's STA thread. Never uses UI Automation TextPattern: native providers in
/// Chromium/Electron crash with access violations and spawning helper processes stalls every gesture.
/// </summary>
public static class SelectionCaptureService
{
    internal const int MaxChars = 24000;

    public static async Task<SelectionCaptureOutcome> CaptureSelectionAsync(
        bool fromHotkey,
        Func<uint,Task<string?>> tryGetClipboard,
        CancellationToken ct = default)
    {
        var target = Win32Interop.GetForegroundWindow();
        const string changed = "取词时前台窗口已切换，请在原窗口重试。";
        const string nothing = "原窗口未返回可复制的文字，请尝试 截图翻译。";
        if (target == 0) return new(null, false, changed);
        // Synthetic Ctrl+C in a terminal sends SIGINT.
        if (Win32Interop.IsForegroundTerminalProcess())
            return new(null, false, "终端中不模拟复制，请先手动复制或用 截图翻译。");
        if (!fromHotkey) await Task.Delay(45, ct);
        if (target != Win32Interop.GetForegroundWindow()) return new(null, false, changed);

        uint seqBefore = Win32Interop.GetClipboardSequenceNumber();
        DataObject? backup;
        try
        {
            backup = Snapshot();
            if (seqBefore != Win32Interop.GetClipboardSequenceNumber()) return new(null, false, "剪贴板正在变化，请稍后重试。");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or
            InvalidOperationException or NotSupportedException or IOException)
        {
            return new(null, false, "无法安全备份剪贴板，已保留原内容。请尝试 截图翻译。");
        }

        ct.ThrowIfCancellationRequested();
        // After injecting copy, finish the restore even when a caller cancels.
        if (!await Task.Run(() => Win32Interop.TrySendCtrlC(target, seqBefore), ct))
            return new(null, false, "未能发送复制指令，请松开按键后重试。");
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(15);
            uint copiedSequence = Win32Interop.GetClipboardSequenceNumber();
            if (copiedSequence == seqBefore) continue;
            // Some apps write several formats in sequence; wait until the clipboard settles.
            await Task.Delay(30);
            if (Win32Interop.GetClipboardSequenceNumber() != copiedSequence) continue;
            string? copied;
            try
            {
                copied = (await tryGetClipboard(copiedSequence))?.Trim();
            }
            finally
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (Win32Interop.GetClipboardSequenceNumber() != copiedSequence) break;
                    try
                    {
                        if (backup is null) Clipboard.Clear();
                        else Clipboard.SetDataObject(backup, copy: true);
                        break;
                    }
                    catch (System.Runtime.InteropServices.COMException) { await Task.Delay(20); }
                }
            }
            ct.ThrowIfCancellationRequested();
            if (target != Win32Interop.GetForegroundWindow()) return new(null, true, changed);
            if (copied?.Length > MaxChars) return new(null, true, "选区超过 24000 字，请分段划选。");
            return string.IsNullOrEmpty(copied) ? new(null, true, nothing) : new(copied, true);
        }
        return new(null, false, nothing);
    }

    // Decline to inject Ctrl+C if restoring common representations would discard private data.
    internal static bool CanRestoreFormats(IEnumerable<string> formats) =>
        formats.All(f => f is "UnicodeText" or "Text" or "OEMText" or "Locale" or "System.String"
            or "HTML Format" or "Rich Text Format" or "Csv" or "PNG" or "Preferred DropEffect"
            or "FileDrop" or "FileName" or "FileNameW" or "Bitmap" or "DeviceIndependentBitmap" or "Format17");

    private static DataObject? Snapshot()
    {
        // Materialize common formats before Ctrl+C invalidates the original OLE object.
        var source = Clipboard.GetDataObject();
        if (source is null) return null;
        if (!CanRestoreFormats(source.GetFormats(false))) throw new NotSupportedException();
        var result = new DataObject();
        if (source.GetDataPresent(DataFormats.FileDrop))
        {
            var files = Clipboard.GetFileDropList();
            if (files.Count == 0) throw new NotSupportedException();
            result.SetFileDropList(files);
        }
        if (source.GetDataPresent(DataFormats.Bitmap))
        {
            var bitmap = Clipboard.GetImage() ?? throw new NotSupportedException();
            result.SetImage(bitmap.Clone());
        }
        foreach (var format in new[] { DataFormats.UnicodeText, DataFormats.Html, DataFormats.Rtf,
                     DataFormats.CommaSeparatedValue, "PNG", "Preferred DropEffect" })
        {
            if (!source.GetDataPresent(format, false)) continue;
            object value = source.GetData(format, false) switch
            {
                string text => text,
                MemoryStream stream => new MemoryStream(stream.ToArray()),
                _ => throw new NotSupportedException()
            };
            result.SetData(format, value);
        }
        if (result.GetFormats().Length == 0 && source.GetFormats().Length > 0)
            throw new NotSupportedException();
        return result.GetFormats().Length == 0 ? null : result;
    }
}
