using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AvaStudio.Models;

namespace AvaStudio.Services.Playback;

/// <summary>批量操作只通知一次，避免界面对每个新条目重建一次整个队列。</summary>
internal sealed class PlaybackQueue : ObservableCollection<MediaItem>
{
    public int AddRange(IEnumerable<MediaItem> source)
    {
        var paths = new HashSet<string>(Items.Select(item => item.Path), MediaPath.Comparer);
        var additions = source.Where(item => paths.Add(item.Path)).ToList();
        if (additions.Count > 0)
        {
            CheckReentrancy();
            foreach (var item in additions)
            {
                Items.Add(item);
            }

            NotifyReset();
        }

        return additions.Count;
    }

    public int Replace(IReadOnlyList<MediaItem> source, MediaItem current)
    {
        // 先读后写，允许从正在浏览的队列自身发起播放。
        var paths = new HashSet<string>(source.Count, MediaPath.Comparer);
        var replacement = new List<MediaItem>(source.Count);
        var currentIndex = -1;
        foreach (var item in source)
        {
            if (!paths.Add(item.Path))
            {
                continue;
            }

            if (MediaPath.Comparer.Equals(item.Path, current.Path))
            {
                currentIndex = replacement.Count;
            }

            replacement.Add(item);
        }

        if (currentIndex < 0)
        {
            currentIndex = replacement.Count;
            replacement.Add(current);
        }

        CheckReentrancy();
        Items.Clear();
        foreach (var item in replacement)
        {
            Items.Add(item);
        }

        NotifyReset();
        return currentIndex;
    }

    private void NotifyReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
