using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// bevel-aqr7 Task 14 fix round 2, Finding 1: proves <see cref="TaskbarView.ApplyComponentRegion"/>
/// ITSELF — the real production call site, not a test's own stand-in filter — composes the stacks
/// region, and ONLY the stacks region, when handed the FULL migrated component list (Start,
/// WindowStrip, Stack, Tray, Clock, ShowDesktop).
///
/// <para><b>Both halves matter, and each has been the live bug at some point.</b> Composing NOTHING
/// was the state this test asserted up to the stacks switchover, while the bar still rendered stacks
/// from a hand-built <c>ItemsControl</c>; composing EVERYTHING would hand the host five instance
/// types it has no manifest for, costing an inert placeholder slot each, beside hand-built XAML that
/// still renders those same five. The filter is what keeps the migration type by type (spec §1), so
/// it is asserted from the outside: the real method, a realistic list, and a count of what came
/// out.</para>
///
/// <para>Driven through the <c>InternalsVisibleTo</c> seam <c>Bevel.Taskbar.csproj</c> already grants
/// this assembly (the one <c>WorkAreaMitigator</c> and <c>RemoteComponentChannel.OnBusMessage</c>
/// also rely on) rather than by calling <see cref="ComponentBarHost.ApplyAsync"/> directly — a test
/// that filtered the list itself would pass even with the production filter deleted, which is exactly
/// how the ghost-placeholder Critical got through undetected the first time.</para>
/// </summary>
[Collection("TaskbarTheme")]
public class ComponentRegionFilterTests : IDisposable
{
    // A real folder, so the Stack instance the migration emits resolves to something the component
    // can enumerate — and NOT the stock ~/Downloads that BevelSettings.DefaultStacks names, because
    // a unit test must not walk the developer's own home directory.
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "bevel-regionfilter-" + Guid.NewGuid().ToString("N")[..8]);

    public ComponentRegionFilterTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [AvaloniaFact]
    public async Task ApplyComponentRegion_composes_the_stacks_and_only_the_stacks()
    {
        var model = new ShellModel(null, null, null, usage: TestUsage.Scratch());
        var vm = new TaskbarViewModel(model, new StartMenuViewModel(model));
        var view = new TaskbarView { DataContext = vm };

        // Initialize with an empty component list; OnLoaded's InitComponentRegion builds the real
        // host and runs one (empty) ApplyComponentRegion pass, exactly as the live app does.
        view.Initialize(new BevelSettings());
        var window = new TaskbarWindow(null, rows: 1) { Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var host = view.ComponentHost;
        Assert.NotNull(host);

        // The REALISTIC full list a real settings.db produces: Start, WindowStrip, Stack, Tray,
        // Clock and ShowDesktop.
        var full = TaskbarComponentsMigration.BuildDefaultList(
            new BevelSettings { TaskbarStacks = new[] { _dir } });
        Assert.True(full.Select(i => i.TypeId).Distinct().Count() > 1,
            "the default migrated list should contain more than one component type");
        Assert.True(full.Length > 2, "the premise: there is more here than the one type that passes");

        view.ApplyComponentRegion(new BevelSettings { TaskbarComponents = full });

        // ApplyComponentRegion fires ApplyAsync via Task.Run and returns immediately; pump the
        // dispatcher until the background run's UI-thread hop lands.
        await PumpUntil(() => host!.Slots.Count > 0, TimeSpan.FromSeconds(10));

        var slot = Assert.Single(host!.Slots);
        Assert.Equal(TaskbarComponentTypes.Stack, slot.TypeId);
        Assert.False(slot.IsInert);

        window.Close();
    }

    private static async Task PumpUntil(Func<bool> ready, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ready())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
