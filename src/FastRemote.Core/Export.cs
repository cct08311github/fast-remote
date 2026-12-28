using System.Text;

namespace FastRemote.Core;

/// <summary>
/// The hosts as a table that the import reads again. No passwords, approvals, key files or accepted servers.
/// Separators: the cells are apart by commas, each in quotes. The import takes a tab, a comma or a semicolon, whichever the
/// first line has, in that order. Excel is known to use the list separator of the Windows region when it opens a .csv file,
/// so where that is a semicolon a double click may show each line in one cell; this has not been tried. So that no part cut
/// off there runs as a formula, an apostrophe also goes in front of such a part inside a cell, and the import takes it away.
/// What does not come back as it was: options, favorites, account names, group colors and empty groups are not in the table;
/// a slash in a group name comes back in its full-width form; names and notes come back cleaned and cut at 200 characters
/// with line ends as spaces; and the import puts everything under a new group of its own.
/// </summary>
public static class Export
{
    public static byte[] Csv(Inventory inventory, IEnumerable<Host>? hosts = null)
    {
        var text = new StringBuilder();
        Row("名稱", "位址", "協定", "連接埠", "群組", "帳號", "備註", "標籤");
        foreach (var host in hosts ?? inventory.Hosts)
        {
            var account = inventory.AccountOf(host);
            var user = account is null ? "" : account.Domain.Length > 0 ? $"{account.Domain}\\{account.User}" : account.User;
            // A slash takes groups apart, so one inside a name becomes its full-width form.
            var path = string.Join(" / ", inventory.GroupsOf(host).Select(g => g.Name.Replace('/', '／').Replace('\\', '＼')).Reverse());
            Row(host.Name, host.Address, host.Protocol.ToString().ToUpperInvariant(), host.Port == 0 ? "" : $"{host.Port}", path, user, host.Note, string.Join("; ", host.Tags));
        }
        // The mark at the start makes Excel read the file as UTF-8.
        return [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text.ToString())];

        void Row(params string[] cells)
        {
            // Every cell is in quotes. A spreadsheet that takes another separator than the comma does not see them as such,
            // so what follows a separator inside a cell must not start a formula either.
            for (var i = 0; i < cells.Length; i++)
                text.Append(i == 0 ? "\"" : ",\"").Append(Harmless(cells[i]).Replace("\"", "\"\"")).Append('"');
            text.Append("\r\n");
        }
    }

    /// <summary>
    /// A spreadsheet runs a cell that starts like a formula. An apostrophe in front makes it plain text. The same at the
    /// start of every part that a separator or a line end can cut off.
    /// </summary>
    private static string Harmless(string cell)
    {
        var result = new StringBuilder(cell.Length);
        for (var i = 0; i < cell.Length; i++)
        {
            if ((i == 0 || Cuts(cell[i - 1])) && StartsLikeFormula(cell.AsSpan(i))) result.Append('\'');
            result.Append(cell[i]);
        }
        return result.ToString();
    }

    /// <summary>Takes away the marks of <see cref="Harmless"/>.</summary>
    internal static string Unmarked(string cell)
    {
        var result = new StringBuilder(cell.Length);
        var start = true;
        for (var i = 0; i < cell.Length; i++)
        {
            var mark = start && cell[i] == '\'' && StartsLikeFormula(cell.AsSpan(i + 1));
            // What follows a mark that is taken away is not the start of another part.
            start = Cuts(cell[i]);
            if (!mark) result.Append(cell[i]);
        }
        return result.ToString();
    }

    private static bool Cuts(char c) => c is ',' or ';' or '\t' or '\r' or '\n';

    // Apostrophes are passed over too, so that a name which really starts with one and then a sign comes back as it was.
    private static bool StartsLikeFormula(ReadOnlySpan<char> cell)
    {
        foreach (var c in cell)
        {
            if (c is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' or '＝' or '＋' or '－' or '＠') return true;
            // Nor does a quote stop a spreadsheet from reading what follows it.
            if (c is not ('\'' or '"') && !char.IsWhiteSpace(c)) return false;
        }
        return false;
    }
}
