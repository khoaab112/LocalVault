using System.Windows.Media.Imaging;

namespace LocalVault.App.Timeline;

/// <summary>
/// Bộ nhớ đệm Thumbnail LRU giới hạn dung lượng (thread-safe):
/// - Chỉ giữ N thumbnail được dùng gần nhất (mặc định 600 ~ 12–40 MB RAM)
/// - Tự động đẩy bỏ mục cũ nhất từng cái một thay vì Clear() toàn bộ gây giật lag đọc lại HDD!
/// </summary>
public sealed class LruThumbnailCache
{
    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Value)>> _map;
    private readonly LinkedList<(string Key, BitmapImage Value)> _order = new();

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            lock (_sync)
                return _map.Count;
        }
    }

    public LruThumbnailCache(int capacity = 600)
    {
        _capacity = Math.Max(64, capacity);
        _map = new Dictionary<string, LinkedListNode<(string, BitmapImage)>>(_capacity, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGet(string key, out BitmapImage? value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    public void Set(string key, BitmapImage value)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                _order.Remove(existing);
                _order.AddFirst(existing);
                return;
            }

            if (_map.Count >= _capacity && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }

            var node = _order.AddFirst((key, value));
            _map[key] = node;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _map.Clear();
            _order.Clear();
        }
    }

    public int TrimTo(int maxItems)
    {
        int target = Math.Max(0, maxItems);
        int removed = 0;
        lock (_sync)
        {
            while (_map.Count > target && _order.Last is { } oldest)
            {
                _order.RemoveLast();
                _map.Remove(oldest.Value.Key);
                removed++;
            }
        }
        return removed;
    }
}
