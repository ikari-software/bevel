using Avalonia;
using Avalonia.Controls;

namespace Bevel.Taskbar;

/// <summary>Holds Start's place at the leading edge while showing it further along the bar. Measuring
/// ignores <see cref="Shift"/>, so the strip beside it never resizes. Arranging applies it, so Start's
/// bounds really move and whatever is open on it (menu, context menu, tip) follows. A render transform
/// would leave those behind: Avalonia moves an open popup only when its target's bounds change.</summary>
public sealed class StartSlot : Decorator
{
    private Vector _shift;

    internal Vector Shift
    {
        get => _shift;
        set
        {
            if (_shift == value) return;
            _shift = value;
            InvalidateArrange();
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect((Point)_shift, finalSize));
        return finalSize;
    }
}
