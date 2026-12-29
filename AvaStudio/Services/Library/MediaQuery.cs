using AvaStudio.Models;

namespace AvaStudio.Services.Library;

internal enum MediaOrder { Title, Artist, Album, Modified }

internal static class MediaQuery
{
    /// <summary>独立的后台查询，保留资料库优先级。只对匹配项生成拼音排序键。</summary>
    public static MediaItem[] Select(IEnumerable<MediaItem> source, MediaOrder order, bool descending,
        string? search = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var query = search?.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            source = source.Where(item =>
            {
                token.ThrowIfCancellationRequested();
                return item.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || item.DisplayArtist.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || item.DisplayAlbum.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || item.DisplayGenre.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            }).DistinctBy(static item => item.Path, MediaPath.Comparer);
        }

        if (order == MediaOrder.Modified)
        {
            long Modified(MediaItem item)
            {
                token.ThrowIfCancellationRequested();
                return item.FileModifiedTicks;
            }

            return (descending ? source.OrderByDescending(Modified) : source.OrderBy(Modified)).ToArray();
        }

        string SortKey(MediaItem item)
        {
            token.ThrowIfCancellationRequested();
            return LibraryTextSort.GetSortKey(order switch
            {
                MediaOrder.Artist => item.DisplayArtist,
                MediaOrder.Album => item.DisplayAlbum,
                _ => item.DisplayTitle,
            });
        }

        var sorted = descending
            ? source.OrderByDescending(SortKey, StringComparer.Ordinal)
            : source.OrderBy(SortKey, StringComparer.Ordinal);
        return sorted.ThenBy(item => item.DisplayTitle, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
