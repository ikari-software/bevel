using Avalonia.Threading;
using Bevel.Core;
using Bevel.UI;

namespace Bevel.App;

/// <summary>Says once what this Bevel cannot do, where the user could take it for the finished thing:
/// the Linux preview and the demo.</summary>
/// <param name="Id">Names the file that remembers that the user has seen it.</param>
public sealed record PreviewNotice(string Id, string Title, string Message)
{
    public static readonly PreviewNotice Linux = new("linux-preview", "Bevel for Linux is a preview",
        "The taskbar cannot show your open windows or tray icons yet. The Start menu and Filer work, and Filer changes your real files.");

    public static readonly PreviewNotice Demo = new("demo", "Bevel demo",
        "The windows, tray icons and programs you see are made up. Filer is not: it moves, renames and deletes your real files.");

    public void ShowOnce() => _ = Task.Run(() =>
    {
        try
        {
            if (!FirstTime(BevelConfigDir.Path)) return;
            Dispatcher.UIThread.Post(() => _ = new ConfirmDialog(Title, Message, "OK", notice: true).ConfirmAsync(null));
        }
        catch (Exception ex) { Console.Error.WriteLine($"[notice] {ex.Message}"); }
    });

    internal bool FirstTime(string configDir)
    {
        var seen = Path.Combine(configDir, Id + "-notice-seen");
        if (File.Exists(seen)) return false;
        Directory.CreateDirectory(configDir);
        File.WriteAllText(seen, "");
        return true;
    }
}
