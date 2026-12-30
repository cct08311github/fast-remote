using System.Security.Cryptography;

namespace FastRemote.Core;

/// <summary>
/// The names of the AppContainers of the connections, and the record of each one, see docs/design/appcontainer.md. A record
/// is an empty file in "containers" below the program's folder, named like the container. The main program writes it before
/// it makes the container and holds it with an exclusive lock as long as the container is in use. A record whose lock can be
/// had has no owner left, and its container may be cleaned away. Nothing but such a record is ever touched.
/// </summary>
/// <remarks>Nothing here calls Windows: making and deleting the containers is for another part.</remarks>
public sealed class Containers
{
    private const string Prefix = "fastremote.conn.";
#if FASTREMOTE_CHECKS
    private const string TestPrefix = "fastremote.test.loopback.";
#endif
    private const int RandomBytes = 16;
#if FASTREMOTE_CHECKS
    /// <summary>How many fixed names there are for the self-tests.</summary>
    public const int TestNames = 8;
#endif

    private readonly string _folder;
#if FASTREMOTE_CHECKS
    private readonly bool _isSelfTest;

    /// <param name="dataFolder">The program's own folder, %LOCALAPPDATA%\FastRemote.</param>
    /// <param name="isSelfTest">Only then do the fixed test names count, which a loopback exemption of the checks can name.</param>
    public Containers(string dataFolder, bool isSelfTest = false)
    {
        _folder = Path.Combine(dataFolder, "containers");
        _isSelfTest = isSelfTest;
    }
#else
    public Containers(string dataFolder) => _folder = Path.Combine(dataFolder, "containers");
#endif

    /// <summary>
    /// Whether this is the SID of an AppContainer: more than one number after "S-1-15-2-". One number is a group of many
    /// of them, such as all packages. Only such a SID may be named in an access list.
    /// </summary>
    public static bool IsConnectionSid(string sid)
    {
        const string packages = "S-1-15-2-";
        if (!sid.StartsWith(packages, StringComparison.Ordinal)) return false;
        var numbers = sid[packages.Length..].Split('-');
        // A SID has at most 15, and the 2 above is one of them.
        return numbers.Length is > 1 and <= 14
            && numbers.All(n => uint.TryParse(n, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _));
    }

    /// <summary>A name of its own for one connection, too long to be guessed or to come twice. Windows takes up to 64 characters.</summary>
    public static string NewName() => Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(RandomBytes));

#if FASTREMOTE_CHECKS
    /// <summary>One of the fixed names of the self-tests, 1 to <see cref="TestNames"/>.</summary>
    public string TestName(int number)
    {
        if (!_isSelfTest) throw new InvalidOperationException("The fixed names are only for the self-tests.");
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, TestNames);
        return TestPrefix + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
#endif

    /// <summary>Whether this is exactly a name that this program makes. No name with a part of a path passes.</summary>
    public bool IsName(string name)
    {
        if (name.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var random = name.AsSpan(Prefix.Length);
            return random.Length == 2 * RandomBytes && !random.ContainsAnyExcept("0123456789abcdef");
        }
#if FASTREMOTE_CHECKS
        return _isSelfTest && name.Length == TestPrefix.Length + 1 && name.StartsWith(TestPrefix, StringComparison.Ordinal)
            && name[^1] >= '1' && name[^1] <= '0' + TestNames;
#else
        return false;
#endif
    }

    /// <summary>
    /// Writes the record of a new container and holds it. Before the container is made, so that none can exist without one.
    /// </summary>
    /// <exception cref="IOException">The record is there already, or cannot be written.</exception>
    public ContainerRecord Take(string name)
    {
        if (!IsName(name)) throw new ArgumentException("Not a name of a container of this program.", nameof(name));
        Directory.CreateDirectory(_folder);
        if (IsLink(new DirectoryInfo(_folder))) throw new IOException("The folder of the records is a link.");
        var path = Path.Combine(_folder, name);
        return new ContainerRecord(name, path, new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
    }

    /// <summary>
    /// The records that have no owner: the name is exactly right and the lock can be had. Each is held when it is given, so
    /// that no one else cleans it at the same time; the caller removes or disposes it. Links are not followed.
    /// </summary>
    public IEnumerable<ContainerRecord> Ownerless()
    {
        var folder = new DirectoryInfo(_folder);
        if (!folder.Exists || IsLink(folder)) yield break;
        foreach (var file in folder.GetFiles())
        {
            if (!IsName(file.Name)) continue;
            FileStream held;
            try
            {
                if (IsLink(file)) continue;
                held = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            // Held by its owner, gone meanwhile, or not to be opened: not ours to clean.
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { continue; }
            yield return new ContainerRecord(file.Name, file.FullName, held);
        }
    }

    private static bool IsLink(FileSystemInfo entry) => entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;
}

/// <summary>
/// The record of one container, held. Disposing lets go and keeps the record, so that a later clean-up finds it: for a
/// container that could not be deleted.
/// </summary>
public sealed class ContainerRecord : IDisposable
{
    private readonly string _path;
    private readonly FileStream _held;

    internal ContainerRecord(string name, string path, FileStream held) => (Name, _path, _held) = (name, path, held);

    /// <summary>The name of the container.</summary>
    public string Name { get; }

    /// <summary>After the container is deleted. False when the record stays, to be tried again.</summary>
    public bool Remove()
    {
        // Windows does not delete a file that is held. Who takes it in between finds a container that is gone already.
        _held.Dispose();
        try
        {
            File.Delete(_path);
            return true;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _held.Dispose();
}
