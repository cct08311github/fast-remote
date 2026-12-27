using System.Text;

namespace FastRemote.Core;

/// <summary>Finds hosts while somebody types. Everything that can be prepared is prepared once.</summary>
public sealed class Search
{
    private readonly Entry[] _entries;

    public Search(Inventory inventory) => _entries = [.. inventory.Hosts.Select(host => new Entry(
        host, Fold(host.Name), Fold(host.Address), Fold(inventory.PathOf(host)), Fold(host.Note), [.. host.Tags.Select(Fold)]))];

    /// <summary>
    /// The hosts that have every word somewhere, best first. A name that starts with the word is better than one that has
    /// it inside, and both are better than a hit in the address, the group, a tag or the note.
    /// </summary>
    public IReadOnlyList<Host> Find(string text, int most = 50)
    {
        var words = Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<(int Score, int Order, Host Host)>();
        for (var i = 0; i < _entries.Length; i++)
        {
            var score = _entries[i].Host.Favorite ? 1 : 0;
            var all = true;
            foreach (var word in words)
            {
                var one = _entries[i].Score(word);
                if (one == 0) { all = false; break; }
                score += one;
            }
            if (all) hits.Add((score, i, _entries[i].Host));
        }
        hits.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Order.CompareTo(b.Order));
        return [.. hits.Take(most).Select(h => h.Host)];
    }

    /// <summary>Upper and lower case, and the full-width letters of Chinese input methods, count as the same.</summary>
    internal static string Fold(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
            result.Append(char.ToLowerInvariant(c switch { '\u3000' => ' ', >= '\uFF01' and <= '\uFF5E' => (char)(c - 0xFEE0), _ => c }));
        return result.ToString();
    }

    private sealed record Entry(Host Host, string Name, string Address, string Path, string Note, string[] Tags)
    {
        public int Score(string word)
        {
            var at = Name.IndexOf(word, StringComparison.Ordinal);
            if (at == 0) return Name.Length == word.Length ? 200 : 100;
            if (at > 0) return char.IsLetterOrDigit(Name[at - 1]) ? 60 : 80;
            if (Address.StartsWith(word, StringComparison.Ordinal)) return 50;
            if (Address.Contains(word, StringComparison.Ordinal)) return 40;
            if (Path.Contains(word, StringComparison.Ordinal)) return 20;
            foreach (var tag in Tags)
                if (tag.Contains(word, StringComparison.Ordinal)) return 15;
            return Note.Contains(word, StringComparison.Ordinal) ? 10 : 0;
        }
    }
}
