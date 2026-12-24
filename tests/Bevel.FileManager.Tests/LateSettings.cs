using Bevel.Core;

namespace Bevel.FileManager.Tests;

/// <summary>Settings as a Filer process has them: <see cref="Current"/> changes only when the core answers
/// (<see cref="Publish"/>), and a write can fail.</summary>
internal sealed class LateSettings : ISettingsService
{
    private BevelSettings _core = new();

    public BevelSettings Current { get; private set; } = new();
    public bool Fail { get; set; }
    public int Version => 0;
    public event Action? Changed;

    public Task UpdateAsync(Action<BevelSettings> update, CancellationToken ct = default)
    {
        if (Fail) return Task.FromException(new IOException("shell-core is not connected"));
        var next = Current.Clone();
        update(next);
        _core = next;
        return Task.CompletedTask;
    }

    public void Publish()
    {
        Current = _core.Clone();
        Changed?.Invoke();
    }

    public ThemeOverrides ThemeOverridesFor(string themeId) => new();
    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task UpdateThemeOverridesAsync(string themeId, Action<ThemeOverrides> update, CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> ReloadIfChangedAsync(CancellationToken ct = default) => Task.FromResult(false);
    public string SnapshotJson() => "{}";
    public Task ApplyPatchJsonAsync(string patchJson, CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }
}
