using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using System.Text.RegularExpressions;

namespace EmbyRemotePlayer.Views;

/// <summary>跨页面共享的展示层格式化助手（时长 / 时钟 / 容量 / 码率）。</summary>
internal static class UiFormat
{
    public static string Duration(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{(int)time.TotalHours}小时{time.Minutes}分" : $"{Math.Max(1, time.Minutes)}分钟";

    public static string Clock(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";

    public static string Bytes(long? bytes)
    {
        if (bytes is null or <= 0) return "未知";
        var value = (double)bytes.Value;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    public static string Bitrate(long? bitsPerSecond)
    {
        if (bitsPerSecond is null or <= 0) return "未知";
        return bitsPerSecond >= 1_000_000
            ? $"{bitsPerSecond.Value / 1_000_000d:0.##} Mbps"
            : $"{bitsPerSecond.Value / 1000d:0.#} Kbps";
    }
}

/// <summary>
/// 浏览列表去重：共享服务器常把同一标题列出两份（正常刮削条目 + 指向同一影片的
/// 原始文件名 "{tmdb-…}" 条目）。渲染前折叠，纯文件夹需严格年份匹配才并入影片组。
/// </summary>
internal static partial class BrowseDedupe
{
    private static readonly Regex TrailingYearPattern =
        new(@"\s*[\(（](?<year>\d{4})[\)）]\s*$", RegexOptions.Compiled);

    public static IReadOnlyList<EmbyItem> DeduplicateBrowseItems(IReadOnlyList<EmbyItem> items)
    {
        if (items.Count < 2) return items;

        var result = new List<EmbyItem>(items.Count);
        // name-key → candidates. Plain folders join the movie group but require a strict
        // year match so a real "Season 1"-style folder can never collapse onto a movie.
        var buckets = new Dictionary<string, List<(int Index, int Year, bool Strict)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var nameKey = BuildDedupeNameKey(item);
            var year = ResolveItemYear(item);
            var strict = IsPlainFolderItem(item);

            if (nameKey is not null && buckets.TryGetValue(nameKey, out var candidates))
            {
                var merged = false;
                for (var i = 0; i < candidates.Count; i++)
                {
                    var (index, existingYear, existingStrict) = candidates[i];
                    var compatible = existingYear == year
                                     || (!strict && !existingStrict && (existingYear == 0 || year == 0));
                    if (!compatible) continue;

                    // Keep one entry per title — preferring the one that carries artwork.
                    var existing = result[index];
                    if (string.IsNullOrWhiteSpace(existing.OwnPrimaryImageTag) &&
                        !string.IsNullOrWhiteSpace(item.OwnPrimaryImageTag))
                    {
                        result[index] = item;
                        candidates[i] = (index, year == 0 ? existingYear : year, existingStrict || strict);
                    }
                    merged = true;
                    break;
                }
                if (merged) continue;
            }

            if (nameKey is not null)
            {
                (buckets.TryGetValue(nameKey, out var list) ? list : buckets[nameKey] = []).Add((result.Count, year, strict));
            }
            result.Add(item);
        }

        var collapsed = items.Count - result.Count;
        if (collapsed > 0)
            LogService.Info($"Collapsed {collapsed} duplicate entr{(collapsed == 1 ? "y" : "ies")} while rendering a browse list.");
        return result;
    }

    private static bool IsPlainFolderItem(EmbyItem item) =>
        item.Type is "Folder" or "VideoFolder";

    private static int ResolveItemYear(EmbyItem item)
    {
        if (item.ProductionYear is int year) return year;
        // Raw-filename entries often carry the year only inside the name, e.g. "xx (2019) {tmdb-…}".
        var match = TrailingYearPattern.Match(ItemNameCleaner.Clean(item.Name ?? string.Empty));
        return match.Success && int.TryParse(match.Groups["year"].Value, out var parsed) ? parsed : 0;
    }

    private static string? BuildDedupeNameKey(EmbyItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Name)) return null;
        var name = TrailingYearPattern.Replace(ItemNameCleaner.Clean(item.Name!), string.Empty).Trim();
        if (name.Length == 0) return null;

        // Unscraped movies come back as Type "Video" (or plain "Folder") while their
        // properly scraped twin is a "Movie" — normalize all into one video group.
        var typeGroup = item.Type is "Movie" or "Video" or "MusicVideo" or "Folder" or "VideoFolder" ? "V" : item.Type;
        return $"{typeGroup}|{item.SeriesId}|{item.ParentIndexNumber ?? 0}|{item.IndexNumber ?? 0}|{name}";
    }
}

/// <summary>卡片视图模型工厂（Home 行与 Browse 网格共用）。</summary>
internal static class MediaCards
{
    public static List<MediaCardViewModel> CreateCards(IReadOnlyList<EmbyItem> items) =>
        items.Select(item => new MediaCardViewModel(item)).ToList();
}
