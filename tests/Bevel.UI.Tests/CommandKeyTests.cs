using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace Bevel.UI.Tests;

public class CommandKeyTests
{
    [Theory]
    [InlineData(KeyModifiers.Control, false, true)]
    [InlineData(KeyModifiers.Meta, false, false)]   // the Windows key is not a command key
    [InlineData(KeyModifiers.Control, true, true)]
    [InlineData(KeyModifiers.Meta, true, true)]
    [InlineData(KeyModifiers.Shift, true, false)]
    public void Cmd_counts_only_on_a_mac(KeyModifiers mods, bool mac, bool down) => Assert.Equal(down, CommandKey.IsDown(mods, mac));

    [Theory]
    [InlineData("Ctrl+C", "Cmd+C")]
    [InlineData("Ctrl+Shift+N", "Cmd+Shift+N")]
    [InlineData("Alt+F4", "Cmd+W")]
    [InlineData("Delete", "Cmd+Back")]
    [InlineData("F5", "F5")]
    public void Menus_show_the_mac_shortcut_on_a_mac(string windows, string mac)
    {
        Assert.Equal(KeyGesture.Parse(mac), CommandKey.Gesture(KeyGesture.Parse(windows), true));
        Assert.Equal(KeyGesture.Parse(windows), CommandKey.Gesture(KeyGesture.Parse(windows), false));
    }

    [AvaloniaFact]
    public void Nested_menu_items_and_tooltips_are_both_changed()
    {
        var copy = new MenuItem { Header = "Copy", InputGesture = KeyGesture.Parse("Ctrl+C") };
        var button = new Button();
        ToolTip.SetTip(button, "Paste (Ctrl+V)");
        var root = new StackPanel { Children = { new Menu { Items = { new MenuItem { Header = "Edit", Items = { copy } } } }, button } };
        CommandKey.Localize(root, true);
        Assert.Equal(KeyGesture.Parse("Cmd+C"), copy.InputGesture);
        Assert.Equal("Paste (⌘V)", ToolTip.GetTip(button));
    }
}
