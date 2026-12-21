using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Text.RegularExpressions;
using Ether.Services;

namespace Ether.Views;

internal static class SpeechHighlighter
{
    public static void Attach(Window window, params FrameworkElement[] controls)
    {
        Action? restore = null;
        void Update(SpeechRange? range)
        {
            restore?.Invoke();
            restore = null;
            if (range is null || window.IsLoaded && !window.IsVisible) return;
            foreach (var element in controls)
            {
                if(window.IsLoaded && !element.IsVisible) continue;
                var text = element is TextBox input ? input.Text : ((TextBlock)element).Text;
                if (Map(text, range) is not { } span) continue;
                var (start,length) = span;
                if (element is TextBox box)
                {
                    var oldStart = box.SelectionStart;
                    var oldLength = box.SelectionLength;
                    bool oldHighlight = box.IsInactiveSelectionHighlightEnabled;
                    box.IsInactiveSelectionHighlightEnabled = true;
                    SelectSentence(box,start,length);
                    restore = () =>
                    {
                        box.IsInactiveSelectionHighlightEnabled = oldHighlight;
                        if (box.SelectionStart == start && box.SelectionLength == length && box.Text == text)
                        {
                            // Restoring the previous caret must not rewind the reading viewport.
                            double offset=box.VerticalOffset;
                            box.Select(oldStart,oldLength);
                            if(box.IsVisible)box.ScrollToVerticalOffset(offset);
                        }
                    };
                }
                else
                {
                    var block = (TextBlock)element;
                    block.Inlines.Clear();
                    block.Inlines.Add(new Run(text[..start]));
                    var mark = new Run(text.Substring(start,length))
                        { Background = Brushes.Gold, Foreground = Brushes.Black };
                    block.Inlines.Add(mark);
                    block.Inlines.Add(new Run(text[(start+length)..]));
                    if (block.IsVisible) mark.BringIntoView();
                    restore = () => { if (mark.Parent == block) block.Text = text; };
                }
                break;
            }
        }
        SpeechService.CurrentSentenceChanged += Update;
        window.Closed += (_,_) => SpeechService.CurrentSentenceChanged -= Update;
    }

    internal static void SelectSentence(TextBox box,int start,int length)
    {
        int first=box.GetFirstVisibleLineIndex(),last=box.GetLastVisibleLineIndex();
        int begin=box.GetLineIndexFromCharacterIndex(start);
        int end=box.GetLineIndexFromCharacterIndex(start+Math.Max(0,length-1));
        box.Select(start,length);
        if(begin<0 || first<0 || last<first)return;
        if(begin<first || end>last)
            box.ScrollToLine(Math.Max(0,begin-1));
    }

    internal static (int Start,int Length)? Map(string text, SpeechRange range)
    {
        if(range.Start<0 || range.Length<=0 || range.Start>range.Text.Length-range.Length)return null;
        if (text == range.Text) return (range.Start,range.Length);
        if (text.Trim() == range.Text) return (text.Length - text.TrimStart().Length + range.Start,range.Length);
        if (SpeechService.CleanForTranslatedSpeech(text) != range.Text) return null;

        // Match the cleaner: strip ruby first, coalesce whitespace, then trim.
        // Map only the requested interval instead of allocating a list per page.
        int index=0,first=-1,space=-1;
        int stop=range.Start+range.Length;
        foreach(Match match in Regex.Matches(text,@"\[[^\]]+\]|\s+|."))
        {
            int pos=match.Index;
            if(text[pos]=='[' && match.Length>1)continue;
            if(char.IsWhiteSpace(text[pos]))
            {
                if(index>0 && space<0)space=pos;
                continue;
            }
            if(space>=0)
            {
                if(index==range.Start)first=space;
                if(++index==stop)return (first,pos-first);
                space=-1;
            }
            if(index==range.Start)first=pos;
            if(++index==stop)return (first,pos+1-first);
        }
        return null;
    }
}
