using System.Collections.Concurrent;

namespace FishyNet.Core.Packets;

/// <summary>
/// Thread-safe, zero-allocation O(domain length) reversed-label suffix trie for DNS sinkhole matching.
/// Supports exact domain matches and arbitrary subdomain matches (e.g. rule "ads.example.com" matches
/// "ads.example.com" and "sub.ads.example.com", while NOT matching "myads.example.com").
/// </summary>
public sealed class DomainMatcher
{
    private sealed class TrieNode
    {
        public readonly ConcurrentDictionary<string, TrieNode> Children = new(StringComparer.OrdinalIgnoreCase);
        public volatile bool IsTerminal;
    }

    private readonly Lock _writeLock = new();
    private readonly ConcurrentDictionary<string, byte> _rules = new(StringComparer.OrdinalIgnoreCase);
    private volatile TrieNode _root = new();

    public int Count => _rules.Count;
    public bool IsEmpty => _rules.IsEmpty;
    public IReadOnlyCollection<string> Rules => (IReadOnlyCollection<string>)_rules.Keys;

    public void Clear()
    {
        lock (_writeLock)
        {
            _rules.Clear();
            _root = new TrieNode();
        }
    }

    public void SetRules(IEnumerable<string> domains)
    {
        lock (_writeLock)
        {
            _rules.Clear();
            var nextRoot = new TrieNode();
            foreach (string raw in domains)
            {
                string? normalized = NormalizeRule(raw);
                if (normalized is null) continue;
                _rules[normalized] = 1;
                InsertIntoNode(nextRoot, normalized);
            }
            _root = nextRoot;
        }
    }

    public void Add(string domain)
    {
        string? normalized = NormalizeRule(domain);
        if (normalized is null) return;

        lock (_writeLock)
        {
            if (_rules.TryAdd(normalized, 1))
            {
                InsertIntoNode(_root, normalized);
            }
        }
    }

    public void Remove(string domain)
    {
        string? normalized = NormalizeRule(domain);
        if (normalized is null) return;

        lock (_writeLock)
        {
            if (_rules.TryRemove(normalized, out _))
            {
                // Rebuild compact trie on rare removal to avoid stale branches
                var nextRoot = new TrieNode();
                foreach (string rule in _rules.Keys)
                {
                    InsertIntoNode(nextRoot, rule);
                }
                _root = nextRoot;
            }
        }
    }

    /// <summary>
    /// Zero-allocation O(domain length) suffix lookup using .NET 9/10 AlternateLookup on ConcurrentDictionary.
    /// </summary>
    public bool IsMatch(ReadOnlySpan<char> queriedDomain)
    {
        if (_rules.IsEmpty || queriedDomain.IsEmpty)
        {
            return false;
        }

        // Trim trailing dot if present (FQDN)
        if (queriedDomain[^1] == '.')
        {
            queriedDomain = queriedDomain[..^1];
            if (queriedDomain.IsEmpty) return false;
        }

        TrieNode current = _root;
        int end = queriedDomain.Length;

        while (end > 0)
        {
            int dot = queriedDomain[..end].LastIndexOf('.');
            ReadOnlySpan<char> label = dot >= 0
                ? queriedDomain[(dot + 1)..end]
                : queriedDomain[..end];

            if (label.IsEmpty)
            {
                return false;
            }

            ConcurrentDictionary<string, TrieNode>.AlternateLookup<ReadOnlySpan<char>> lookup =
                current.Children.GetAlternateLookup<ReadOnlySpan<char>>();

            if (!lookup.TryGetValue(label, out TrieNode? next))
            {
                return false;
            }

            if (next.IsTerminal)
            {
                return true;
            }

            current = next;
            end = dot;
        }

        return false;
    }

    private static string? NormalizeRule(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim().TrimStart('*').Trim('.').ToLowerInvariant();
        return trimmed.Length > 0 ? trimmed : null;
    }

    private static void InsertIntoNode(TrieNode root, string normalizedDomain)
    {
        TrieNode current = root;
        int end = normalizedDomain.Length;

        while (end > 0)
        {
            int dot = normalizedDomain.LastIndexOf('.', end - 1);
            string label = dot >= 0
                ? normalizedDomain.Substring(dot + 1, end - dot - 1)
                : normalizedDomain.Substring(0, end);

            if (label.Length == 0) break;

            current = current.Children.GetOrAdd(label, static _ => new TrieNode());
            end = dot;
        }

        current.IsTerminal = true;
    }
}
