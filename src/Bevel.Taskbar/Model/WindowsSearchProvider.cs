using Bevel.Core.Search;

namespace Bevel.Taskbar;

/// <summary>Start and the overview use the invoking bar's projection, including the same Space filter.</summary>
internal sealed class WindowsSearchProvider(StartMenuViewModel start) : ISearchProvider
{
    public string SectionId => "windows";
    public string SectionTitle => "Open windows";
    public int Order => 1;
    public bool RunsInline => true;
    public TimeSpan Debounce => TimeSpan.Zero;
    public TimeSpan Budget => TimeSpan.FromMilliseconds(100);

    public Task QueryAsync(string query, int maxResults, Action<IReadOnlyList<SearchHit>> publish, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        var scope = start.WindowSource().Where(w => !w.IsClosing && !w.IsAppPresence);
        var hits = new List<SearchHit>();
        foreach (var item in SearchRanker.Rank(scope, w => w.Title + " " + w.AppId, query).Take(maxResults))
        {
            var owner = item.Pid;
            var app = item.BundleId;
            hits.Add(new SearchHit(item.Title, item.AppId,
                SearchRanker.RankOf(item.Title + " " + item.AppId, query),
                () =>
                {
                    if (item.IsClosing || owner != item.Pid || app != item.BundleId ||
                        !start.WindowSource().Contains(item)) return Task.CompletedTask;
                    start.OnSelectWindow?.Invoke();
                    return item.SelectWindowAsync();
                }, item));
        }
        publish(hits);
        return Task.CompletedTask;
    }
}
