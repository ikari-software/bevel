using Bevel.Core;

namespace Bevel.Taskbar;

/// <summary>A one-shot edit of ordinary appearance and grouping settings. Pins, toolbars, history,
/// shortcuts and native claims are never part of a preset or its undo.</summary>
/// <param name="Size">Null keeps the user's size, except Big, which belongs to "2020" and leaves with it.</param>
/// <param name="StartLabel">Empty shows only the Start logo. Null means "has a caption": it keeps the
/// user's own wording and restores the default only when the caption is empty.</param>
internal readonly record struct TaskbarArrangement(TaskbarGroupingMode Grouping, TaskbarButtonLabels Labels,
    bool Anchored, TaskbarEdge Edge, TaskbarAlignment Alignment, TaskbarDisplayMode Displays, int Rows, bool Hide,
    TaskbarButtonSize? Size = null, string? StartLabel = null,
    bool StartBeside = false)
{
    internal static readonly (string Name, string Description, TaskbarArrangement Layout)[] Choices =
    [
        ("Classic", "Individual windows, labels where they fit, and a single row on the primary display.",
            new(TaskbarGroupingMode.Never, TaskbarButtonLabels.Auto, false, TaskbarEdge.Bottom,
                TaskbarAlignment.Leading, TaskbarDisplayMode.Primary, 1, false)),
        ("Grouped", "Keep pins first. Combine an app’s windows when the strip fills up.",
            new(TaskbarGroupingMode.WhenFull, TaskbarButtonLabels.Auto, true, TaskbarEdge.Bottom,
                TaskbarAlignment.Leading, TaskbarDisplayMode.Primary, 1, false)),
        ("Dock", "Center a single row of grouped app icons. A mark under a pinned app means it’s running.",
            new(TaskbarGroupingMode.Always, TaskbarButtonLabels.IconOnly, true, TaskbarEdge.Bottom,
                TaskbarAlignment.Center, TaskbarDisplayMode.Primary, 1, false)),
        ("2020", "Large app icons in the center, without labels, and a Start button beside them that shows only its logo.",
            new(TaskbarGroupingMode.Always, TaskbarButtonLabels.IconOnly, true, TaskbarEdge.Bottom,
                TaskbarAlignment.Center, TaskbarDisplayMode.Primary, 1, false, TaskbarButtonSize.Big, "", true)),
    ];

    internal static TaskbarArrangement Read(BevelSettings s) =>
        new(s.TaskbarGrouping, s.TaskbarButtonLabels, s.TaskbarAnchorPins, s.TaskbarEdge,
            s.TaskbarAlignment, s.TaskbarDisplayMode, s.TaskbarRows, s.TaskbarAutoHide,
            s.TaskbarButtonSize, s.TaskbarStartLabel, s.TaskbarStartBesideButtons);

    internal void Write(BevelSettings s, TaskbarArrangement? replacing = null)
    {
        if (s.TaskbarLocked) return;
        // An intervening edit from the user or a different surface wins over Undo.
        var expected = replacing ?? Read(s);
        if (s.TaskbarGrouping == expected.Grouping) s.TaskbarGrouping = Grouping;
        if (s.TaskbarButtonLabels == expected.Labels) s.TaskbarButtonLabels = Labels;
        if (s.TaskbarAnchorPins == expected.Anchored) s.TaskbarAnchorPins = Anchored;
        if (s.TaskbarEdge == expected.Edge) s.TaskbarEdge = Edge;
        if (s.TaskbarAlignment == expected.Alignment) s.TaskbarAlignment = Alignment;
        if (s.TaskbarDisplayMode == expected.Displays) s.TaskbarDisplayMode = Displays;
        if (s.TaskbarRows == expected.Rows) s.TaskbarRows = Rows;
        if (s.TaskbarAutoHide == expected.Hide) s.TaskbarAutoHide = Hide;
        if (s.TaskbarStartBesideButtons == expected.StartBeside) s.TaskbarStartBesideButtons = StartBeside;
        if (s.TaskbarButtonSize == expected.Size)
            s.TaskbarButtonSize = Size ??
                (s.TaskbarButtonSize == TaskbarButtonSize.Big ? TaskbarButtonSize.Normal : s.TaskbarButtonSize);
        if (s.TaskbarStartLabel == expected.StartLabel)
            s.TaskbarStartLabel = StartLabel ??
                (s.TaskbarStartLabel.Length == 0 ? BevelSettings.DefaultStartLabel : s.TaskbarStartLabel);
    }

    /// <summary>What Undo returns to when another preset follows: this arrangement, plus whatever the user
    /// changed after <paramref name="written"/>, the last preset, was saved.</summary>
    internal TaskbarArrangement KeepingEdits(TaskbarArrangement written, TaskbarArrangement now)
    {
        var s = new BevelSettings { TaskbarLocked = false };
        now.Write(s);
        Write(s, written);
        return Read(s);
    }
}

public partial class OnboardingWindow
{
    private bool _syncingArrangement;
    private TaskbarArrangement? _beforePreset, _lastPreset;

    private void WireArrangements()
    {
        ArrangementCombo.ItemsSource = TaskbarArrangement.Choices.Select(pair => pair.Name).ToArray();
        ArrangementCombo.SelectionChanged += (_, _) => DescribeArrangement();
        ArrangementCombo.SelectedIndex = 0;
        LockCheck.IsCheckedChanged += (_, _) => DescribeArrangement();
        TryArrangement.Click += async (_, _) => await ChangeArrangement(false);
        UndoArrangement.Click += async (_, _) => await ChangeArrangement(true);
    }

    private void DescribeArrangement()
    {
        bool unlocked = LockCheck.IsChecked != true;
        TryArrangement.IsEnabled = unlocked;
        UndoArrangement.IsEnabled = unlocked && _beforePreset != null;
        if (ArrangementCombo.SelectedIndex < 0) return;
        ArrangementDetail.Text = unlocked
            ? TaskbarArrangement.Choices[ArrangementCombo.SelectedIndex].Description
            : "Unlock the taskbar to change its arrangement.";
    }

    private async Task ChangeArrangement(bool undo)
    {
        if (_settings.Current.TaskbarLocked || ArrangementCombo.SelectedIndex < 0) return;
        TaskbarArrangement before = default, written = default;
        var chosen = undo ? _beforePreset : TaskbarArrangement.Choices[ArrangementCombo.SelectedIndex].Layout;
        if (chosen is not { } target) return;
        var expected = undo ? _lastPreset : null;
        TryArrangement.IsEnabled = UndoArrangement.IsEnabled = false;
        try
        {
            await EditPropertiesAsync(s =>
            {
                before = TaskbarArrangement.Read(s);
                target.Write(s, expected);
                written = TaskbarArrangement.Read(s);   // Undo compares against what was really saved
            });
            var current = _settings.Current;
            if (undo) _beforePreset = _lastPreset = null;
            else
            {
                _beforePreset = _beforePreset is { } first && _lastPreset is { } last
                    ? first.KeepingEdits(last, before) : before;
                _lastPreset = written;
            }
            _syncingArrangement = true;
            GroupingCombo.SelectedIndex = (int)current.TaskbarGrouping;
            LabelModeCombo.SelectedIndex = (int)current.TaskbarButtonLabels;
            AnchorPinsCheck.IsChecked = current.TaskbarAnchorPins;
            EdgeCombo.SelectedIndex = (int)current.TaskbarEdge;
            AlignmentCombo.SelectedIndex = (int)current.TaskbarAlignment;
            DisplayCombo.SelectedIndex = (int)current.TaskbarDisplayMode;
            RowsSlider.Value = current.TaskbarRows;
            AutoHideCheck.IsChecked = current.TaskbarAutoHide;
            StartBesideCheck.IsChecked = current.TaskbarStartBesideButtons;
            ButtonSizeCombo.SelectedIndex = (int)current.TaskbarButtonSize;
            StartLabelBox.Text = current.TaskbarStartLabel;
            ApplyLive?.Invoke(current);
            DescribeArrangement();
        }
        catch (Exception ex)
        {
            DescribeArrangement();
            ArrangementDetail.Text = "Couldn’t change the arrangement. Try again.";
            TaskbarLog.Swallowed("Change taskbar arrangement", ex);
        }
        finally { _syncingArrangement = false; }
    }
}
