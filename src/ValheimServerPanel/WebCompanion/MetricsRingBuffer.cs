namespace ValheimServerPanel.WebCompanion;

public sealed class MetricsRingBuffer
{
    private readonly MetricPoint[] _items;
    private readonly object _lock = new();
    private int _head;
    private int _count;

    public int Capacity => _items.Length;

    public MetricsRingBuffer(int capacity = 60)
    {
        _items = new MetricPoint[Math.Max(10, capacity)];
    }

    public void Add(MetricPoint point)
    {
        lock (_lock)
        {
            _items[_head] = point;
            _head = (_head + 1) % _items.Length;
            if (_count < _items.Length)
            {
                _count++;
            }
        }
    }

    public List<MetricPoint> Snapshot()
    {
        lock (_lock)
        {
            var result = new List<MetricPoint>(_count);
            int start = (_head - _count + _items.Length) % _items.Length;
            for (int i = 0; i < _count; i++)
            {
                int idx = (start + i) % _items.Length;
                result.Add(_items[idx]);
            }
            return result;
        }
    }
}
