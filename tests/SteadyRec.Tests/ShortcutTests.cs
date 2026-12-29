using SteadyRec.Core;
using Xunit;

namespace SteadyRec.Tests;

public sealed class ShortcutTests
{
    [Theory]
    [InlineData("Ctrl+Shift+F9", KeyModifiers.Ctrl | KeyModifiers.Shift, 0x78)]
    [InlineData("F8", KeyModifiers.None, 0x77)]
    [InlineData("Win+Shift+R", KeyModifiers.Win | KeyModifiers.Shift, 'R')]
    [InlineData("Ctrl+Alt+Shift+7", KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Shift, '7')]
    [InlineData("Ctrl+Shift+Page Up", KeyModifiers.Ctrl | KeyModifiers.Shift, 0x21)]
    public void Text_and_keys_belong_together(string text, KeyModifiers modifiers, int key)
    {
        Assert.Equal(new Shortcut(modifiers, key), Shortcut.Parse(text));
        Assert.Equal(text, new Shortcut(modifiers, key).ToString());
    }

    [Theory]
    [InlineData("Ctrl+C")]      // copying would stop working everywhere
    [InlineData("Shift+A")]
    [InlineData("R")]
    [InlineData("Ctrl+Alt+V")]  // AltGr+V is @ on a Hungarian keyboard
    [InlineData("Ctrl+Shift+Enter")]
    [InlineData("Hyper+F9")]
    [InlineData("Ctrl+")]
    [InlineData("")]
    [InlineData(null)]
    public void Combinations_that_get_in_the_way_are_refused(string? text) => Assert.Null(Shortcut.Parse(text));

    [Theory]
    [InlineData("Ctrl+Shift+F9", "Ctrl+Shift+F10", "Ctrl+Shift+F9", "Ctrl+Shift+F10")]
    [InlineData("", "", "", "")]                              // switched off stays off
    [InlineData("nonsense", "Ctrl+C", "Ctrl+Shift+F9", "Ctrl+Shift+F10")]
    [InlineData("Ctrl+Shift+F5", "ctrl+shift+f5", "Ctrl+Shift+F5", "")] // one combination cannot do two things
    public void Settings_only_keep_usable_shortcuts(string record, string pause, string expectedRecord, string expectedPause)
    {
        var settings = new AppSettings { RecordShortcut = record, PauseShortcut = pause }.Checked();
        Assert.Equal((expectedRecord, expectedPause), (settings.RecordShortcut, settings.PauseShortcut));
    }
}
