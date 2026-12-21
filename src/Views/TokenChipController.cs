using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

internal sealed class TokenChipController
{
    internal static TextBlock Punctuation(string text,bool compact)
    {
        var label=new TextBlock {Text=text,FontSize=compact?12:13,
            VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(1,0,3,compact?6:7)};
        label.SetResourceReference(TextBlock.ForegroundProperty,"TextTertiaryBrush");
        return label;
    }

    internal static Border Truncated(bool compact)
    {
        var label=new TextBlock {Text=$"仅显示前 {OfflineDictionaryService.MaxInteractiveTokens} 个片段",FontSize=compact?10:10.5};
        label.SetResourceReference(TextBlock.ForegroundProperty,"TextTertiaryBrush");
        var badge=new Border {Child=label,CornerRadius=new CornerRadius(8),
            Padding=new Thickness(8,4,8,4),Margin=new Thickness(2,2,0,5)};
        badge.SetResourceReference(Border.BackgroundProperty,"IosWellFillBrush");
        return badge;
    }

    private Border? _lockedChipBorder;
    public void Reset() => _lockedChipBorder = null;

    public Border Build(FrameworkElement owner, TokenSegment tok, Action<TokenSegment> inspect, Action<TokenSegment, Border> select, bool compact)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

        var reading = tok.DisplayReading;
        if (tok.IsKnown && !string.IsNullOrWhiteSpace(reading) && reading != tok.Surface)
        {
            var label = new TextBlock
            {
                Text = reading,
                FontFamily = (FontFamily)owner.FindResource("AppCjkFont"),
                FontSize = compact ? 9.5 : 10,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            stack.Children.Add(label);
        }

        stack.Children.Add(new TextBlock
        {
            Text = tok.Surface,
            FontFamily = (FontFamily)owner.FindResource("AppCjkFont"),
            FontSize = compact ? 12.5 : 13.5,
            FontWeight = tok.IsKnown ? FontWeights.Medium : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        ((TextBlock)stack.Children[stack.Children.Count - 1]).SetResourceReference(TextBlock.ForegroundProperty,tok.IsKnown ? "TextPrimaryBrush" : "TextSecondaryBrush");
        var chip = new Border
        {
            Tag = tok.IsKnown,
            Child = stack,
            Cursor = Cursors.Hand,
            CornerRadius = new CornerRadius(compact ? 9 : 10),
            Padding = compact ? new Thickness(7, 3, 7, 4) : new Thickness(8, 3, 8, 5),
            Margin = new Thickness(0, 0, 5, 5),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        RestoreBrushes(chip);

        chip.MouseEnter += (_, _) =>
        {
            if (chip != _lockedChipBorder)
            {
                chip.SetResourceReference(Border.BackgroundProperty,"TokenHover");
                chip.SetResourceReference(Border.BorderBrushProperty,"IosBlueBrush");
            }
            inspect(tok);
        };
        chip.MouseLeave += (_, _) =>
        {
            if (chip != _lockedChipBorder)
                RestoreBrushes(chip);
        };
        chip.MouseLeftButtonUp += (_, _) => select(tok, chip);
        return chip;
    }

    private static void RestoreBrushes(Border chip)
    {
        bool known=chip.Tag is true;
        chip.SetResourceReference(Border.BackgroundProperty,known?"StudySurface":"IosWellFillBrush");
        chip.SetResourceReference(Border.BorderBrushProperty,known?"TokenBorder":"IosHairlineBrush");
    }

    public void Lock(Border chip)
    {
        if (_lockedChipBorder!=null) RestoreBrushes(_lockedChipBorder);
        _lockedChipBorder=chip;
        chip.SetResourceReference(Border.BorderBrushProperty,"IosBlueBrush");
        chip.SetResourceReference(Border.BackgroundProperty,"TokenSelection");
    }
}
