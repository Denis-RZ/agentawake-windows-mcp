// WPF controls have no windows of their own, so focus and modifier keys reach them in a different way.
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

static class Wpf
{
    [STAThread]
    static void Main()
    {
        var first = Named(new TextBox(), "First");
        var second = Named(new TextBox(), "Second");
        var result = Named(new TextBox { IsReadOnly = true }, "Result");
        var button = new Button { Content = "Press" };
        button.Click += (s, e) => result.Text = "Pressed";
        var panel = new StackPanel();
        foreach (var control in new Control[] { first, second, button, result })
            panel.Children.Add(control);
        var window = new Window { Title = "Wpf", Width = 300, Height = 200, Content = panel };
        window.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers != ModifierKeys.None)
                result.Text = Keyboard.Modifiers + " S";
        };
        new Application().Run(window);
    }

    static TextBox Named(TextBox box, string name)
    {
        AutomationProperties.SetName(box, name);
        return box;
    }
}
