using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using FastRemote.Core;
using Microsoft.Win32;

namespace FastRemote.App;

/// <summary>
/// Where the Remote Desktop control reads which certificate of a server the person accepted: CertHash, the SHA-256 of it,
/// under the name of the server, without a port. With the checked certificate there, the control does not ask again and does
/// not take another one. The key is the person's own, which a process of low integrity cannot write. Its rights stay as
/// they are, but for a read entry for the container of one connection.
/// </summary>
/// <remarks>
/// A value that the person had from the Remote Desktop program of Windows is written over, once they have accepted a
/// certificate here, and does not come back. When the record here goes, the value goes only if it is still ours; one that
/// was changed since stays. A list that was changed outside the program loses its records without this.
/// One value for each name: two ports of one name share it. It is written right before each start. When a second one starts
/// before the first control has read it, the first finds a certificate that it was not given, and Windows warns or ends the
/// connection; connecting again writes it again. An address that is IPv6 has not been measured.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class ControlRecord
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers\";
    // Reading an access list and writing it back must not overlap with another change: the lock is for this process, the
    // mutex for the same person's FastRemote in another session of Windows.
    private static readonly Lock Gate = new();
    private const string Busy = "Another FastRemote is working with the records of the servers.";

    public static void Write(string host, string fingerprint)
    {
        // It would name another key, below this one.
        if (host.Contains('\\')) throw new IOException("The address cannot be the name of a server.");
        var done = Alone(() =>
        {
            using var key = Registry.CurrentUser.CreateSubKey(Servers + host);
            key.SetValue("CertHash", Convert.FromHexString(fingerprint), RegistryValueKind.Binary);
        });
        if (!done) throw new IOException(Busy);
    }

    /// <summary>Takes out the value for this name, only if it is still this certificate.</summary>
    public static void Forget(string host, string fingerprint)
    {
        if (host.Contains('\\')) return;
        try
        {
            Alone(() =>
            {
                using var key = Registry.CurrentUser.OpenSubKey(Servers + host, writable: true);
                if (key?.GetValue("CertHash") is byte[] value && string.Equals(Convert.ToHexString(value), fingerprint, StringComparison.OrdinalIgnoreCase))
                    key.DeleteValue("CertHash", throwOnMissingValue: false);
            });
        }
        // The list is saved already. What stays is a certificate that the person once accepted.
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    /// <summary>
    /// Lets the container of one connection read the key of this host, and no other key: nothing is passed on to keys below.
    /// </summary>
    /// <exception cref="ArgumentException">The SID is not that of one container.</exception>
    /// <exception cref="IOException">The key is not there, or its list does not hold exactly this entry afterwards.</exception>
    public static void Allow(string host, string containerSid)
    {
        if (!Containers.IsConnectionSid(containerSid)) throw new ArgumentException("Not the SID of one container.", nameof(containerSid));
        if (host.Contains('\\')) throw new IOException("The address cannot be the name of a server.");
        var sid = new SecurityIdentifier(containerSid);
        var done = Alone(() =>
        {
            using var key = Registry.CurrentUser.OpenSubKey(Servers + host, RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ReadKey | RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)
                ?? throw new IOException("There is no record of this server.");
            var security = key.GetAccessControl(AccessControlSections.Access);
            security.AddAccessRule(new RegistryAccessRule(sid, RegistryRights.ReadKey, AccessControlType.Allow));
            key.SetAccessControl(security);
            if (Entries(key.GetAccessControl(AccessControlSections.Access), sid) is not [{
                    IsInherited: false, AccessControlType: AccessControlType.Allow, RegistryRights: RegistryRights.ReadKey,
                    InheritanceFlags: InheritanceFlags.None, PropagationFlags: PropagationFlags.None,
                }])
                throw new IOException("The list of the key does not hold the entry as it was written.");
        });
        if (!done) throw new IOException(Busy);
    }

    /// <summary>
    /// Takes the entries of this SID out of the keys of all servers. Inherited entries and those of others stay. A key
    /// whose list cannot be read is left alone: nothing was added to it here.
    /// </summary>
    /// <returns>False when a key that has such an entry could not be changed, or the records are in use elsewhere.</returns>
    /// <exception cref="ArgumentException">The SID is not that of one container.</exception>
    public static bool Withdraw(string containerSid) => Withdraw(containerSid, (servers, sid) =>
    {
        var all = true;
        foreach (var name in servers.GetSubKeyNames())
        {
            try
            {
                using var key = servers.OpenSubKey(name, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadPermissions);
                if (key is null || !HasOwn(key.GetAccessControl(AccessControlSections.Access), sid)) continue;
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or SecurityException) { continue; }
            all &= Purge(servers, name, sid);
        }
        return all;
    });

    /// <summary>The same for the key of one host only, the one that <see cref="Allow"/> added the entry to.</summary>
    /// <returns>False when the entry may still be there: also when the list of the key cannot be read.</returns>
    public static bool Withdraw(string containerSid, string host) =>
        // Nothing was added for such a name.
        Withdraw(containerSid, (servers, sid) => host.Contains('\\') || Purge(servers, host, sid));

    private static bool Withdraw(string containerSid, Func<RegistryKey, SecurityIdentifier, bool> work)
    {
        if (!Containers.IsConnectionSid(containerSid)) throw new ArgumentException("Not the SID of one container.", nameof(containerSid));
        var sid = new SecurityIdentifier(containerSid);
        var all = true;
        var done = Alone(() =>
        {
            using var servers = Registry.CurrentUser.OpenSubKey(Servers.TrimEnd('\\'));
            if (servers is not null) all = work(servers, sid);
        });
        return done && all;
    }

    /// <summary>Takes this SID's own entries out of one key. False when that could not be done.</summary>
    private static bool Purge(RegistryKey servers, string name, SecurityIdentifier sid)
    {
        try
        {
            using var key = servers.OpenSubKey(name, RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
            // Gone meanwhile, and its list with it.
            if (key is null) return true;
            var security = key.GetAccessControl(AccessControlSections.Access);
            if (!HasOwn(security, sid)) return true;
            security.PurgeAccessRules(sid);
            key.SetAccessControl(security);
            return !HasOwn(key.GetAccessControl(AccessControlSections.Access), sid);
        }
        // The last one is for a list that is not in the order that can be changed.
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Does the work while no other change is made, on this thread, which also releases the mutex. False, and nothing done,
    /// when the mutex cannot be had within five seconds.
    /// </summary>
    private static bool Alone(Action work)
    {
        lock (Gate)
        {
            Mutex mutex;
            try
            {
                using var user = WindowsIdentity.GetCurrent();
                mutex = new Mutex(false, $@"Global\FastRemote.ControlRecord.{user.User!.Value}");
            }
            catch (Exception problem) when (problem is UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { return false; }
            using (mutex)
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) return false;
                }
                // Its owner ended without releasing it. It is this thread's now.
                catch (AbandonedMutexException) { }
                try { work(); }
                finally { mutex.ReleaseMutex(); }
                return true;
            }
        }
    }

    private static List<RegistryAccessRule> Entries(RegistrySecurity security, SecurityIdentifier sid) =>
        [.. security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<RegistryAccessRule>().Where(rule => sid.Equals(rule.IdentityReference))];

    private static bool HasOwn(RegistrySecurity security, SecurityIdentifier sid) => Entries(security, sid).Exists(rule => !rule.IsInherited);
}
