using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;

namespace Ether.Views;

public partial class ConfirmationWindow : Window
{
    private ConfirmationWindow(string title, string detail, string action, bool destructive, double scale)
    {
        InitializeComponent();
        Title = title;
        Detail.Text = detail;
        Accept.Content = action;
        if (destructive) Accept.SetResourceReference(BackgroundProperty, "StopFill");
        AutomationProperties.SetHelpText(Accept, detail);
        TextOptions.SetTextFormattingMode(Surface, scale == 1 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
        Surface.LayoutTransform = new ScaleTransform(scale, scale);
        // A held Enter key from the previous screen must never authorize a change.
        Loaded += (_, _) => Back.Focus();
    }

    internal static bool Ask(Window owner, string title, string detail, string action, double scale, bool destructive = false)
    {
        var dialog = new ConfirmationWindow(title, detail, action, destructive, Math.Clamp(scale, .85, 1.5));
        if (owner.IsVisible && owner.WindowState != WindowState.Minimized) dialog.Owner = owner;
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true;
    }

    private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
