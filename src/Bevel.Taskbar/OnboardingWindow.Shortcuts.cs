using Avalonia.Input;
using Avalonia.Interactivity;

namespace Bevel.Taskbar;

public partial class OnboardingWindow
{
    private void WireShortcuts()
    {
        string move = TaskbarShortcuts.Move.Name;
        MoveKeysHint.Text = "Use Tab to change area. Keys 1–9 and 0 activate pins. Add Shift to launch or Ctrl for actions. " +
            $"{move} with Left or Right moves a pin. {move} with Up or Down cycles a group.";
        AnchorPinsHint.Text = "Drag a pinned button to move it. Use 1–9 or 0 while navigating the bar, or " +
            $"{move} with Left or Right to reorder it.";
        var entries = TaskbarShortcuts.Defaults;
        ShortcutAction.ItemsSource = entries.Select(d => d.Name).ToArray();
        void Refresh()
        {
            if (ShortcutAction.SelectedIndex < 0) return;
            var current = new TaskbarShortcuts(_settings.Current.TaskbarShortcuts);
            ShortcutKey.Text = current[entries[ShortcutAction.SelectedIndex].Action].ToString();
            ShortcutMessage.Text = "Select the shortcut field and press a function key or Ctrl with a letter.";
        }
        ShortcutAction.SelectionChanged += (_, _) => Refresh();
        ShortcutAction.SelectedIndex = 0;
        ShortcutKey.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key is Key.Tab or Key.Escape or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift ||
                ShortcutAction.SelectedIndex < 0) return;
            e.Handled = true;
            var current = new TaskbarShortcuts(_settings.Current.TaskbarShortcuts);
            var error = current.TryAssign(entries[ShortcutAction.SelectedIndex].Action, e.Key, e.KeyModifiers);
            if (error != null) { ShortcutMessage.Text = error; return; }
            var gesture = current.Save();
            await PersistAndApply(s => s.TaskbarShortcuts = gesture);
            Refresh();
            if (!_settings.Current.TaskbarShortcuts.SequenceEqual(gesture))
                ShortcutMessage.Text = "Couldn’t save this shortcut. Please try again.";
        }, RoutingStrategies.Tunnel);
        ResetShortcuts.Click += async (_, _) =>
        {
            await PersistAndApply(s => s.TaskbarShortcuts = []);
            Refresh();
        };
    }
}
