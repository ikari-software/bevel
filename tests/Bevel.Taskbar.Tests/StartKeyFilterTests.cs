using System.Runtime.InteropServices;
using Xunit;
using static Bevel.Taskbar.StartKeyFilter;

namespace Bevel.Taskbar.Tests;

/// <summary>Which key presses open Start or reach the taskbar on Windows, and which must be left alone.</summary>
public class StartKeyFilterTests
{
    private const int L = 0x4C, E = 0x45;
    private readonly StartKeyFilter _keys = new();

    private Verdict Down(int key, Mods held = Mods.None, bool owns = true) => _keys.OnKey(key, true, held, owns);
    private Verdict Up(int key, Mods held = Mods.None, bool owns = true) => _keys.OnKey(key, false, held, owns);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ctrl_esc_opens_start_once_and_no_app_sees_it(bool ownsWinKey)
    {
        Assert.Equal(StartKey.Start, Down(Escape, Mods.Ctrl, ownsWinKey).Action);
        var repeat = Down(Escape, Mods.Ctrl, ownsWinKey);
        Assert.True(repeat.Swallow);
        Assert.Null(repeat.Action);
        Assert.True(Up(Escape, Mods.Ctrl, ownsWinKey).Swallow);
        Assert.Equal(default, Up(Escape));
    }

    [Theory]
    [InlineData(Mods.None)]
    [InlineData(Mods.Ctrl | Mods.Shift)]   // Task Manager
    [InlineData(Mods.Alt)]                 // next window
    [InlineData(Mods.Ctrl | Mods.Alt)]
    [InlineData(Mods.Win)]                 // closes Magnifier
    internal void Other_escapes_are_left_alone(Mods held) => Assert.Equal(default, Down(Escape, held));

    [Fact]
    public void A_tap_on_win_opens_start_when_it_is_released()
    {
        Assert.Equal(default, Down(LeftWin));
        Assert.Equal(default, Down(LeftWin, Mods.Win));   // auto-repeat
        Assert.Equal(new Verdict(true, true, StartKey.Start), Up(LeftWin, Mods.Win));
    }

    [Fact]
    public void Win_shortcuts_stay_with_windows()
    {
        Down(LeftWin);
        Assert.Equal(default, Down(E, Mods.Win));
        Assert.Equal(default, Up(E, Mods.Win));
        Assert.Equal(default, Up(LeftWin, Mods.Win));
    }

    [Fact]
    public void Win_works_again_after_the_lock_screen_ate_its_release()
    {
        Down(LeftWin);
        Down(L, Mods.Win);   // no key-up ever arrives
        Assert.Equal(default, Down(LeftWin));
        Assert.Equal(StartKey.Start, Up(LeftWin, Mods.Win).Action);
    }

    [Fact]
    public void Win_t_focuses_the_taskbar_and_letting_go_does_not_open_start()
    {
        Down(RightWin);
        Assert.Equal(new Verdict(true, true, StartKey.Taskbar), Down(T, Mods.Win));
        Assert.True(Up(T, Mods.Win).Swallow);
        Assert.Equal(default, Up(RightWin, Mods.Win));
    }

    [Fact]
    public void Beside_the_windows_taskbar_the_win_key_is_not_ours()
    {
        Down(LeftWin, owns: false);
        Assert.Equal(default, Up(LeftWin, Mods.Win, owns: false));
        Assert.Equal(default, Down(T, Mods.Win, owns: false));
    }

    [Fact]
    public void Typing_is_never_touched()
    {
        for (int key = 1; key < 255; key++)
        {
            if (key is LeftWin or RightWin) continue;
            Assert.Equal(default, Down(key));
            Assert.Equal(default, Up(key));
        }
    }

    // SendInput rejects the whole call when the size is wrong, and Win would then stay "held".
    [Fact]
    public void The_input_structure_has_the_size_windows_expects() =>
        Assert.Equal(40, Marshal.SizeOf<WindowsStartKeys.INPUT>());
}
