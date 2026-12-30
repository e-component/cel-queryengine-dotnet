namespace EComponent.Cel.QueryEngine.Evaluators;

/// <summary>
/// Thread-safe, sharded O(1) Least-Recently-Used (LRU) cache backed by per-shard dictionaries and doubly-linked lists.
/// Uses 16 independent lock shards for production capacities (&gt;= 64) to eliminate lock contention across CPU cores,
/// and reuses <see cref="LinkedListNode{T}"/> instances on cache hits/updates for zero GC allocation on hot paths.
/// </summary>
public sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
{
    public const int DefaultMaxCapacity = 1024;
    public const int MaxExpressionLengthBytes = 8192;
    private const int DefaultShardCount = 16;

    private sealed class Entry(TKey key, TValue value)
    {
        public TKey Key { get; } = key;
        public TValue Value { get; set; } = value;
    }

    private sealed class Shard(int capacity, IEqualityComparer<TKey> comparer)
    {
        private readonly object _sync = new();
        private readonly int _capacity = Math.Max(1, capacity);
        private readonly Dictionary<TKey, LinkedListNode<Entry>> _map = new(Math.Max(4, capacity), comparer);
        private readonly LinkedList<Entry> _list = new();

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _list.Count;
                }
            }
        }

        public bool TryGet(TKey key, out TValue value)
        {
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    if (!ReferenceEquals(_list.First, node))
                    {
                        _list.Remove(node);
                        _list.AddFirst(node);
                    }
                    value = node.Value.Value;
                    return true;
                }
            }
            value = default!;
            return false;
        }

        public bool Put(TKey key, TValue value)
        {
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var existingNode))
                {
                    existingNode.Value.Value = value;
                    if (!ReferenceEquals(_list.First, existingNode))
                    {
                        _list.Remove(existingNode);
                        _list.AddFirst(existingNode);
                    }
                    return false;
                }

                bool evicted = false;
                if (_list.Count >= _capacity && _list.Last is not null)
                {
                    var reusedNode = _list.Last;
                    _list.RemoveLast();
                    _map.Remove(reusedNode.Value.Key);
                    var updatedNode = new LinkedListNode<Entry>(new Entry(key, value));
                    _list.AddFirst(updatedNode);
                    _map[key] = updatedNode;
                    return true;
                }

                var newNode = new LinkedListNode<Entry>(new Entry(key, value));
                _list.AddFirst(newNode);
                _map[key] = newNode;
                return evicted;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _map.Clear();
                _list.Clear();
            }
        }
    }

    private readonly Shard[] _shards;
    private readonly int _shardMask;
    private readonly IEqualityComparer<TKey> _comparer;
    private long _hits;
    private long _misses;
    private long _evictions;

    public BoundedLruCache(int capacity = DefaultMaxCapacity, IEqualityComparer<TKey>? comparer = null)
    {
        int effectiveCapacity = capacity > 0 ? capacity : DefaultMaxCapacity;
        _comparer = comparer ?? EqualityComparer<TKey>.Default;

        int shardCount = effectiveCapacity >= 64 ? DefaultShardCount : 1;
        _shardMask = shardCount - 1;
        _shards = new Shard[shardCount];

        int baseShardCap = effectiveCapacity / shardCount;
        int remainder = effectiveCapacity % shardCount;
        for (int i = 0; i < shardCount; i++)
        {
            _shards[i] = new Shard(baseShardCap + (i < remainder ? 1 : 0), _comparer);
        }
    }

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Evictions => Interlocked.Read(ref _evictions);

    public int Count
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _shards.Length; i++)
            {
                total += _shards[i].Count;
            }
            return total;
        }
    }

    private Shard SelectShard(TKey key)
    {
        if (_shardMask == 0)
        {
            return _shards[0];
        }
        uint hash = (uint)_comparer.GetHashCode(key);
        hash ^= hash >> 16;
        return _shards[hash & (uint)_shardMask];
    }

    public bool TryGet(TKey key, out TValue value)
    {
        if (SelectShard(key).TryGet(key, out value))
        {
            Interlocked.Increment(ref _hits);
            return true;
        }
        Interlocked.Increment(ref _misses);
        return false;
    }

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> valueFactory)
    {
        if (TryGet(key, out var existing))
        {
            return existing;
        }

        TValue created = valueFactory(key);
        Put(key, created);
        return created;
    }

    public void Put(TKey key, TValue value)
    {
        if (SelectShard(key).Put(key, value))
        {
            Interlocked.Increment(ref _evictions);
        }
    }

    public void Clear()
    {
        for (int i = 0; i < _shards.Length; i++)
        {
            _shards[i].Clear();
        }
    }
}
