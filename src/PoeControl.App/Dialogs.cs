using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PoeControl.App;

/// <summary>The two small windows: the confirm before an action, and a switch login.</summary>
static class Dialogs
{
    public static async Task<bool> Confirm(Window owner, string title, string body, IReadOnlyList<string> warnings, string action, bool danger)
    {
        var w = Small(owner, title, 520);
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap });
        foreach (var x in warnings)
            stack.Children.Add(new TextBlock { Text = "⚠ " + x, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#D97706")) });
        var go = new Button { Content = action, Classes = { danger ? "dangerfill" : "accent" }, MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
        go.Click += (_, _) => w.Close(true);
        cancel.Click += (_, _) => w.Close(false);
        stack.Children.Add(Buttons(cancel, go));
        w.Content = stack;
        return await w.ShowDialog<bool?>(owner) == true;
    }

    public static async Task<(string User, string Password)?> Login(Window owner, string title, string detail)
    {
        var w = Small(owner, title, 380);
        var user = new TextBox { PlaceholderText = "user name", Text = "admin" };
        var pass = new TextBox { PlaceholderText = "password", PasswordChar = '•' };
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold });
        stack.Children.Add(new TextBlock { Text = detail, Foreground = new SolidColorBrush(Color.Parse("#6B7280")), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(user);
        stack.Children.Add(pass);
        stack.Children.Add(new TextBlock
        {
            Text = "Saved in Windows Credential Manager as net-diagram's login for this switch; never written to a file.",
            FontSize = 11, Foreground = new SolidColorBrush(Color.Parse("#6B7280")), TextWrapping = TextWrapping.Wrap,
        });
        var save = new Button { Content = "Save", Classes = { "accent" }, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
        (string, string)? result = null;
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(user.Text) || string.IsNullOrEmpty(pass.Text)) return;
            result = (user.Text.Trim(), pass.Text);
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        stack.Children.Add(Buttons(cancel, save));
        w.Content = stack;
        w.Opened += (_, _) => pass.Focus();
        await w.ShowDialog(owner);
        return result;
    }

    static Window Small(Window owner, string title, double width) => new()
    {
        Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = owner.Background,
    };

    static StackPanel Buttons(params Button[] b)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var x in b) p.Children.Add(x);
        return p;
    }
}
