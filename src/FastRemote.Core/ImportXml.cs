using System.Globalization;
using System.Xml;

namespace FastRemote.Core;

/// <summary>
/// The files of Remote Desktop Connection Manager (.rdg) and mRemoteNG (confCons.xml). They are read piece by piece, and
/// only the fields named here are ever asked for, so no password is taken out of them, encrypted or not. Settings that
/// share drives, printers and the like are not taken over.
/// </summary>
public static partial class Import
{
    private const int DeepestElement = 64, MostCharacters = 32 * 1024 * 1024;

    // No value that is used is longer than a few hundred. Longer ones are cut where they are read, so that one of millions of
    // characters is not handed down and worked on again for every host.
    private const int LongestValue = 1024;

    private static string Cut(string value) => value.Length > LongestValue ? value[..LongestValue] : value;

    private sealed class Refused(ImportProblem problem) : Exception
    {
        public ImportProblem Problem { get; } = problem;
    }

    private static List<Found> Xml(byte[] file, CancellationToken cancel, out int unreadable, out ImportProblem problem)
    {
        (unreadable, problem) = (0, ImportProblem.None);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MostCharacters,
            IgnoreComments = true, IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(file, false), settings);
            if (reader.MoveToContent() == XmlNodeType.Element)
            {
                if (reader.LocalName == "RDCMan") return RdcMan(reader, cancel, out unreadable);
                if (reader.LocalName == "Connections") return MRemote(reader, cancel, out unreadable);
            }
            problem = ImportProblem.NotRecognized;
        }
        catch (Refused refused) { problem = refused.Problem; }
        // Also for a document type, which is not allowed at all, and for a file with more characters than the limit.
        catch (Exception broken) when (broken is XmlException or ArgumentException or InvalidOperationException or NotSupportedException) { problem = ImportProblem.Broken; }
        unreadable = 0;
        return [];
    }

    /// <summary>The next element inside the root, at whatever depth; false at the end of the file.</summary>
    private static bool Step(XmlReader reader, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!reader.Read()) return false;
        return reader.Depth <= DeepestElement ? true : throw new Refused(ImportProblem.TooDeep);
    }

    /// <summary>A file, group or server of RDCMan.</summary>
    private sealed class Node
    {
        public Node? Parent;
        public bool IsServer;
        public int Groups;
        public string Name = "", Display = "", Comment = "", User = "", Domain = "", Profile = "";
        // The profile name in capitals, made once.
        public string Wanted = "";
        public string Scope = "";
        public string? Cleaned;
        public int Port;
        public bool OwnUser, OwnPort;
    }

    private static List<Found> RdcMan(XmlReader reader, CancellationToken cancel, out int unreadable)
    {
        unreadable = 0;
        var servers = new List<Node>();
        // A profile belongs to the file or group that defines it, and counts for what is inside that.
        var profiles = new Dictionary<(Node? Owner, string Name), (string User, string Domain)>();
        // The names of the open elements, and the file, group or server that each of them belongs to.
        var open = new List<(string Name, Node? Node)>();
        Node? profile = null;
        while (Step(reader, cancel))
        {
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (open.Count == 0) continue;
                if (open[^1].Name == "credentialsProfile" && profile is not null) { profiles.TryAdd((profile.Parent, profile.Wanted), (profile.User, profile.Domain)); profile = null; }
                open.RemoveAt(open.Count - 1);
                continue;
            }
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                if (open.Count >= 2) Take(open, profile, reader);
                continue;
            }
            if (reader.NodeType != XmlNodeType.Element) continue;

            var name = reader.LocalName;
            var (inside, node) = open.Count > 0 ? open[^1] : ("", null);
            // Lists of favorites and of connected servers are beside the file and repeat what is in it.
            var isNode = name == "file" && open.Count == 0 || name is "group" or "server" && node is { IsServer: false } && inside is "file" or "group";
            if (isNode)
            {
                node = new Node { Parent = node, IsServer = name == "server", Groups = (node?.Groups ?? 0) + (name == "server" ? 0 : 1) };
                if (node.Groups > MostGroups) throw new Refused(ImportProblem.TooDeep);
                if (node.IsServer)
                {
                    if (servers.Count >= MostHosts) throw new Refused(ImportProblem.TooLarge);
                    servers.Add(node);
                }
            }
            // Anything else, such as a smart group, has names of its own which are not those of the group around it.
            else if (inside != "server" && name is not ("properties" or "logonCredentials" or "connectionSettings") && inside is not ("properties" or "logonCredentials" or "connectionSettings"))
                node = null;
            if (name == "credentialsProfile") profile = new Node { Parent = open.LastOrDefault(o => o.Node is not null).Node };
            if (node is not null && name == "profileName" && inside == "logonCredentials") node.Scope = Cut(reader.GetAttribute("scope") ?? "");
            if (node is not null && reader.GetAttribute("inherit") == "None")
            {
                if (name == "logonCredentials") node.OwnUser = true;
                else if (name == "connectionSettings") node.OwnPort = true;
            }
            if (!reader.IsEmptyElement) open.Add((name, node));
        }

        var found = new List<Found>(servers.Count);
        foreach (var server in servers)
        {
            cancel.ThrowIfCancellationRequested();
            var groups = new List<string>();
            for (var group = server.Parent; group is not null; group = group.Parent) groups.Add(group.Cleaned ??= Short(group.Name));
            groups.Reverse();

            var (user, domain) = ("", "");
            for (var at = server; at is not null; at = at.Parent)
            {
                if (!at.OwnUser) continue;
                (user, domain) = IsReference(at) && Saved(at) is { } saved ? saved : (at.User, at.Domain);
                break;
            }
            var port = 0;
            for (var at = server; at is not null; at = at.Parent)
                if (at.OwnPort) { port = at.Port; break; }
            if (domain.Length > 0 && user.Length > 0 && !user.Contains('\\')) user = $"{domain}\\{user}";
            if (Make(server.Display, server.Name, port, Protocol.Rdp, groups, user, server.Comment) is { } one) found.Add(one);
            else unreadable++;
        }
        return found;

        // "Custom" means what is typed beside it, and a global profile is kept by the program, not in the file.
        static bool IsReference(Node at) => at.Profile.Length > 0 && at.Scope != "Global" && !(at.Profile == "Custom" && at.Scope is "" or "Local");

        // The nearest one of that name, from where it is asked for outwards.
        (string User, string Domain)? Saved(Node from)
        {
            for (Node? owner = from; owner is not null; owner = owner.Parent)
                if (profiles.TryGetValue((owner, from.Wanted), out var one)) return one;
            return null;
        }
    }

    /// <summary>A text of RDCMan. The names that are asked for are all there is; a password is passed by.</summary>
    private static void Take(List<(string Name, Node? Node)> open, Node? profile, XmlReader reader)
    {
        var (field, node) = open[^1];
        var section = open[^2].Name;
        if (section is "logonCredentials" or "credentialsProfile")
        {
            var to = section == "credentialsProfile" ? profile : node;
            if (to is null) return;
            if (field == "userName") to.User = Cut(reader.Value).Trim();
            else if (field == "domain") to.Domain = Cut(reader.Value).Trim();
            else if (field == "profileName") (to.Profile, to.Wanted) = (Cut(reader.Value).Trim(), Cut(reader.Value).Trim().ToUpperInvariant());
        }
        else if (node is null) return;
        else if (section == "connectionSettings")
        {
            // A port that is not a number makes the server one that cannot be read.
            if (field == "port") node.Port = int.TryParse(Cut(reader.Value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : -1;
        }
        // Version 2.2 has these directly in the server, later ones in its properties.
        else if (section is "properties" or "server")
        {
            if (field == "name") node.Name = Cut(reader.Value);
            else if (field == "displayName") node.Display = Cut(reader.Value);
            else if (field == "comment") node.Comment = Cut(reader.Value);
        }
    }

    /// <summary>What a folder of mRemoteNG gives to what is in it.</summary>
    private sealed record Folder(IReadOnlyList<string> Groups, string Protocol, string Port, string User, string Domain, string Note);

    private static List<Found> MRemote(XmlReader reader, CancellationToken cancel, out int unreadable)
    {
        unreadable = 0;
        if (string.Equals(reader.GetAttribute("FullFileEncryption"), "true", StringComparison.OrdinalIgnoreCase)) throw new Refused(ImportProblem.Encrypted);
        var found = new List<Found>();
        var root = new Folder([], "", "", "", "", "");
        var open = new Stack<Folder>();
        var count = 0;
        while (Step(reader, cancel))
        {
            if (reader.LocalName != "Node") continue;
            if (reader.NodeType == XmlNodeType.EndElement) { open.TryPop(out _); continue; }
            if (reader.NodeType != XmlNodeType.Element) continue;

            var parent = open.Count > 0 ? open.Peek() : root;
            string Value(string field) => Cut(reader.GetAttribute(field) ?? "");
            string Of(string field, string inherit, string above) =>
                string.Equals(reader.GetAttribute(inherit), "true", StringComparison.OrdinalIgnoreCase) && open.Count > 0 ? above : Value(field);
            var name = Value("Name");
            var protocol = Of("Protocol", "InheritProtocol", parent.Protocol);
            var port = Of("Port", "InheritPort", parent.Port);
            var user = Of("Username", "InheritUsername", parent.User);
            var domain = Of("Domain", "InheritDomain", parent.Domain);
            var note = Of("Descr", "InheritDescription", parent.Note);

            if (reader.GetAttribute("Type") == "Container")
            {
                if (parent.Groups.Count >= MostGroups) throw new Refused(ImportProblem.TooDeep);
                if (!reader.IsEmptyElement) open.Push(new Folder([.. parent.Groups, Short(name)], protocol, port, user, domain, note));
                continue;
            }
            // A connection holds nothing. If a file says otherwise, what is inside stays with the folder around it.
            if (!reader.IsEmptyElement) open.Push(parent);
            if (++count > MostHosts) throw new Refused(ImportProblem.TooLarge);
            Protocol? known = protocol.ToUpperInvariant() switch { "RDP" => Protocol.Rdp, "SSH2" => Protocol.Ssh, "VNC" => Protocol.Vnc, _ => null };
            var number = 0;
            if (domain.Length > 0 && user.Length > 0 && !user.Contains('\\') && known == Protocol.Rdp) user = $"{domain}\\{user}";
            if (known is { } p && (port.Length == 0 || int.TryParse(port, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                && Make(name, Value("Hostname"), number, p, parent.Groups, user, note) is { } one)
                found.Add(one);
            else unreadable++;
        }
        return found;
    }
}
