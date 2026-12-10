using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.FileManager.Components;
using Xunit;

namespace Bevel.FileManager.Tests;

public sealed class ItemViewDragSourceTests
{
    [AvaloniaFact]
    public void Drop_onto_a_folder_row_targets_that_folder()
    {
        var view = new ItemView { ViewMode = ViewMode.Details };
        var window = new Window { Content = view, Width = 600, Height = 400 };
        try
        {
            window.Show();
            var folderPath = new VfsPath("test", "folder");
            view.Items = new IVfsNode[]
            {
                new FakeNode { Path = folderPath, DisplayName = "folder", Kind = VfsNodeKind.Folder,
                               MightHaveChildren = true, TypeDescription = "File Folder" },
            };
            Dispatcher.UIThread.RunJobs();

            var container = Assert.IsAssignableFrom<Control>(view.ItemsControl.ContainerFromIndex(0));
            var point = container.TranslatePoint(
                new Point(container.Bounds.Width / 2, container.Bounds.Height / 2), view)!.Value;
            var transfer = new DataTransfer();
            var item = new DataTransferItem();
            item.SetFile(ItemViewDragDropTests.FakeStorageItem.File("file:///Users/test/report.pdf"));
            transfer.Add(item);
            DropEventArgs? dropped = null;
            view.DropRequested += (_, e) => dropped = e;

            view.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, view, point, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link,
            });

            Assert.NotNull(dropped);
            Assert.Equal(folderPath, dropped!.TargetFolder);
        }
        finally { window.Close(); }
    }
}
