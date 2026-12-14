using System.Diagnostics;
using System.Text;
using System.Windows.Media;
using DesktopOrganizer.Core;
using DesktopOrganizer.Services;

namespace DesktopOrganizer.Views;

public partial class QuickLauncherWindow
{
    private sealed record IndexSource(string Name, string? Path, ImageSource? Icon, int Priority,
        string? Alias, string DisplayName);
    private sealed record PreparedIndexEntry(string Name, string Path, ImageSource? Icon, int Priority, string Terms);
    private Task<bool>? _indexBuildTask;
    private int _catalogVersion;
    private readonly Dictionary<string, string> _pinyinTermsCache = new(StringComparer.Ordinal);
    // 仅后台索引任务访问。null 表示已尝试解析该快捷方式，但没有可用目标。
    private readonly Dictionary<string, string?> _launchTargetCache = new(StringComparer.OrdinalIgnoreCase);

    private Task<bool> EnsureSearchIndexAsync()
    {
        if (_closed) return Task.FromResult(false);
        if (!_catalogDirty) return Task.FromResult(true);
        if (_indexBuildTask is { IsCompleted: false } pending) return pending;
        return _indexBuildTask = BuildSearchIndexAsync();
    }

    /// <summary>合并两份搜索词：同一单词只留一次，避免重复入口把索引撑大。</summary>
    private static string MergeTerms(string existing, string extra)
    {
        if (extra.Length == 0) return existing;
        if (existing.Length == 0) return extra;
        var seen = new HashSet<string>(existing.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);
        var builder = new StringBuilder(existing);
        foreach (var term in extra.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (seen.Add(term)) builder.Append(' ').Append(term);
        return builder.ToString();
    }

    private async Task<bool> BuildSearchIndexAsync()
    {
        try
        {
            while (!_closed && _catalogDirty)
            {
                var version = _catalogVersion;
                // 绑定集合只在 UI 线程读快照，去重和匹配词整理交给后台。
                var sources = new List<IndexSource>();
                // 入口 → 真实启动目标；固定与最近使用只存快捷方式路径，没有这一层就无法与已安装列表合并。
                var launchTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var app in _data.InstalledApps)
                {
                    if (app.ExePath is not { Length: > 0 } entry || app.UsageTargetPath is not { Length: > 0 } target) continue;
                    if (app.CanMatchUsageTarget || !launchTargets.ContainsKey(entry)) launchTargets[entry] = target;
                }
                void Add(string name, string? path, ImageSource? icon, int priority, string? alias = null)
                {
                    var displayName = path is not null && _launcherItems.TryGetValue(path, out var item) ? item.Name : name;
                    if (alias is null && path is not null) launchTargets.TryGetValue(path, out alias);
                    sources.Add(new IndexSource(name, path, icon, priority, alias, displayName));
                }
                foreach (var item in _data.PinnedApps) Add(item.Name, item.ExePath, item.Icon, 0);
                var rank = 1;
                foreach (var item in _data.RecentApps.OrderByDescending(app => app.LastUsed))
                    Add(item.Name, item.ExePath, item.Icon, rank++);
                foreach (var item in _data.SearchableApps.OrderBy(app => app.CanMatchUsageTarget ? 0 : 1))
                    Add(item.Name, item.ExePath, item.Icon, 10000, item.UsageTargetPath);
                foreach (var item in _data.QuickLaunchItems) Add(item.Name, item.TargetPath, item.Icon, 10000);

                var prepared = await Task.Run(() =>
                {
                    // 名称改变时才生成新搜索词，逐键搜索直接使用现有索引。
                    using var pinyin = new PinyinSearchTerms(_pinyinTermsCache);
                    var entries = new Dictionary<string, PreparedIndexEntry>(StringComparer.OrdinalIgnoreCase);
                    // 启动身份 → 已收录的入口键；固定、最近使用与已安装列表指向同一程序时只留一条。
                    var launches = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var source in sources)
                    {
                        if (version != Volatile.Read(ref _catalogVersion)) break;
                        if (!PanelDataService.IsApplicationEntry(source.Path)) continue;
                        var path = source.Path!;
                        var alias = source.Alias;
                        if (alias is null && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                            && !_launchTargetCache.TryGetValue(path, out alias))
                        {
                            alias = PanelDataService.ResolveLaunchTarget(path);
                            if (_launchTargetCache.Count >= 512) _launchTargetCache.Clear();
                            _launchTargetCache[path] = alias;
                        }
                        var terms = string.Join(" ", new[]
                        {
                            source.Name, source.DisplayName, FileName(path), FileName(alias),
                        }.Where(name => !string.IsNullOrWhiteSpace(name))
                            .Distinct(StringComparer.OrdinalIgnoreCase).Select(pinyin.GetTerms));
                        var launch = LaunchIdentity.Of(source.DisplayName, path, alias, null) ?? "path:" + path;
                        if (launches.TryGetValue(launch, out var known) && entries.TryGetValue(known, out var kept))
                        {
                            // 同一程序的两份快捷方式：保留更靠前的优先级，图标和搜索词互补。
                            entries[known] = kept with
                            {
                                Icon = kept.Icon ?? source.Icon,
                                Terms = MergeTerms(kept.Terms, terms),
                                Priority = Math.Min(kept.Priority, source.Priority),
                            };
                            continue;
                        }
                        launches[launch] = path;
                        if (entries.TryGetValue(path, out var existing))
                        {
                            entries[path] = existing with
                            {
                                Icon = existing.Icon ?? source.Icon,
                                Terms = MergeTerms(existing.Terms, terms),
                                Priority = Math.Min(existing.Priority, source.Priority),
                            };
                        }
                        else entries[path] = new PreparedIndexEntry(source.Name, path, source.Icon, source.Priority, terms);
                    }
                    // 查询只决定匹配级别，同级结果的优先级和名称顺序在发布索引前确定。
                    return entries.Values.OrderBy(entry => entry.Priority)
                        .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                });
                if (_closed) return false;
                if (version != _catalogVersion) continue;
                _searchIndex = prepared.Select(entry => new SearchEntry(
                    GetLauncherItem(entry.Name, entry.Path, entry.Icon), entry.Name, entry.Terms, entry.Priority)).ToArray();
                _queryCache.Clear();
                _catalogDirty = false;
            }
            return !_closed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"准备快捷启动索引失败：{ex}");
            if (!_closed && IsVisible && SearchBox.Text.Trim().Length > 0) SearchSummary.Text = "应用索引暂不可用，请重试";
            return false;
        }
    }
}
