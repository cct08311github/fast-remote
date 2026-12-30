using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using FastRemote.Core;

namespace FastRemote.Rdp;

/// <summary>Which part of an AppContainer did not work, for what the person is told.</summary>
public enum ContainerFailure
{
    /// <summary>The record of the container could not be written.</summary>
    Record,
    /// <summary>Windows did not make the profile.</summary>
    Profile,
    /// <summary>The process that was started is not in the container as it has to be.</summary>
    Token,
}

/// <summary>A connection in an AppContainer cannot be started. There is no way of starting it with less.</summary>
public sealed class ContainerException(ContainerFailure failure, int code, string step)
    : Win32Exception(code, $"無法建立連線程序的容器（{step}，錯誤 0x{code:X8}）。")
{
    public ContainerFailure Failure { get; } = failure;
}

/// <summary>
/// The AppContainer of one connection, see docs/design/appcontainer.md: a profile of its own, under a name whose record
/// (<see cref="Containers"/>) is written before the profile is made and held as long as this object lives. It is disposed
/// after the process in it has ended and the handles to it are closed, see <see cref="ConnectionProcess.Start"/>; that
/// first withdraws what was given to the container from outside, then deletes the profile and then the record. When one
/// of these cannot be done, the record stays, for a later clean-up (<see cref="CleanUp(Containers, Func{string, bool})"/>).
/// </summary>
public sealed unsafe partial class AppContainer : IDisposable
{
    /// <summary>internetClient and privateNetworkClientServer. A connection process has these capabilities and no other.</summary>
    public static readonly ImmutableArray<string> Capabilities = ["S-1-15-3-1", "S-1-15-3-3"];
    private const string LowIntegrity = "S-1-16-4096";
    // HRESULT of ERROR_ALREADY_EXISTS.
    internal const int AlreadyExists = unchecked((int)0x800700B7);

    private readonly ContainerRecord _record;
    private readonly IContainerProfiles _profiles;
    private readonly Func<string, bool>? _withdraw;
    private bool _over;

    private AppContainer(ContainerRecord record, IContainerProfiles profiles, Func<string, bool>? withdraw, nint sid, string sidText) =>
        (_record, _profiles, _withdraw, Sid, SidText) = (record, profiles, withdraw, sid, sidText);

    public string Name => _record.Name;
    /// <summary>Freed by <see cref="Dispose"/>.</summary>
    internal nint Sid { get; }
    public string SidText { get; }

    /// <param name="containers">Where the record goes.</param>
    /// <param name="name">A new name, <see cref="Containers.NewName"/>; in a self-test one of <see cref="Containers.TestName"/>.</param>
    /// <param name="withdraw">Takes back, by the text of the SID, what was given to the container from outside. False when
    /// not all of it could be taken back.</param>
    /// <exception cref="ContainerException">No record or no profile. Nothing is left behind that has no record. A profile
    /// that was there already is left as it is, and so is its record, for a later clean-up.</exception>
    public static AppContainer Create(Containers containers, string name, Func<string, bool>? withdraw = null) =>
        Create(containers, name, new WindowsProfiles(), withdraw);

#if FASTREMOTE_CHECKS
    /// <summary>
    /// For the self-tests that reach their own servers on this computer: under the first of the fixed names whose record
    /// can be taken and has no profile. Where there is one, another self-test may be using it: no record of this attempt
    /// stays.
    /// </summary>
    /// <exception cref="ContainerException">As <see cref="Create(Containers, string, Func{string, bool})"/>, also when every
    /// fixed name is taken or has a profile.</exception>
    public static AppContainer CreateForLoopbackTest(Containers containers, Func<string, bool>? withdraw = null) =>
        CreateForLoopbackTest(containers, new WindowsProfiles(), withdraw);

    internal static AppContainer CreateForLoopbackTest(Containers containers, IContainerProfiles profiles, Func<string, bool>? withdraw = null)
    {
        for (var number = 1; ; number++)
        {
            try { return Create(containers, containers.TestName(number), profiles, withdraw, recordIfThere: false); }
            catch (ContainerException problem) when ((problem.Failure == ContainerFailure.Record || problem.NativeErrorCode == AlreadyExists)
                && number < Containers.TestNames) { }
        }
    }
#endif

    /// <param name="recordIfThere">Whether the record stays when the profile was there already.</param>
    internal static AppContainer Create(Containers containers, string name, IContainerProfiles profiles, Func<string, bool>? withdraw = null,
        bool recordIfThere = true)
    {
        ContainerRecord record;
        try { record = containers.Take(name); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            throw new ContainerException(ContainerFailure.Record, problem.HResult, "紀錄檔");
        }
        nint sid = 0;
        var made = false;
        var wasThere = false;
        try
        {
            sid = profiles.Create(name);
            var container = new AppContainer(record, profiles, withdraw, sid, profiles.Text(sid));
            made = true;
            return container;
        }
        catch (ContainerException problem) when (problem.NativeErrorCode == AlreadyExists)
        {
            wasThere = true;
            throw;
        }
        finally
        {
            // Windows leaves the state of a profile open when making it failed. Deleting one that is not there succeeds.
            if (!made)
            {
                if (sid != 0) profiles.Free(sid);
                // A process may live in a profile that was there already.
                if (!wasThere) Delete(record, profiles);
                else if (recordIfThere) record.Dispose();
                else record.Remove();
            }
        }
    }

    /// <summary>After the process has ended and its handles are closed.</summary>
    public void Dispose()
    {
        if (_over) return;
        _over = true;
        // This runs where nobody sees what it throws. The record is let go, so that a later clean-up takes it.
        try
        {
            _profiles.Free(Sid);
            if (_withdraw is null || Withdrawn(_withdraw, SidText)) Delete(_record, _profiles);
            else
            {
                // The profile goes; the record stays, so that the rest is tried again.
                _profiles.Delete(_record.Name);
                _record.Dispose();
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException) { _record.Dispose(); }
    }

    private static bool Withdrawn(Func<string, bool> withdraw, string sid)
    {
        try { return withdraw(sid); }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>
    /// Cleans away the containers that have no owner: for each record without one, what was given to the container is
    /// withdrawn, its profile deleted and then the record removed. When one of these cannot be done, the record stays.
    /// </summary>
    /// <returns>How many are gone.</returns>
    public static int CleanUp(Containers containers, Func<string, bool> withdraw) => CleanUp(containers, withdraw, new WindowsProfiles());

    internal static int CleanUp(Containers containers, Func<string, bool> withdraw, IContainerProfiles profiles)
    {
        var gone = 0;
        foreach (var record in containers.Ownerless())
        {
            using (record)
            {
                try
                {
                    var sid = profiles.Derive(record.Name);
                    string text;
                    try { text = profiles.Text(sid); }
                    finally { profiles.Free(sid); }
                    var withdrawn = Withdrawn(withdraw, text);
                    if (profiles.Delete(record.Name) && withdrawn && record.Remove()) gone++;
                }
                // One that cannot be cleaned away does not keep the others.
                catch (Exception problem) when (problem is not OutOfMemoryException) { }
            }
        }
        return gone;
    }

    /// <summary>For a process that did not end: the profile and the record stay, for a later clean-up.</summary>
    internal void Keep()
    {
        if (_over) return;
        _over = true;
        _profiles.Free(Sid);
        _record.Dispose();
    }

    private static void Delete(ContainerRecord record, IContainerProfiles profiles)
    {
        if (profiles.Delete(record.Name)) record.Remove();
        else record.Dispose();
    }

    /// <summary>Why a process with this token is not in this container as it has to be, or null when it is.</summary>
    internal static string? Refusal(ContainerToken token, string sid)
    {
        if (!token.IsAppContainer) return "不在容器裡";
        if (!string.Equals(token.Sid, sid, StringComparison.Ordinal)) return "容器的識別不符";
        if (token.Capabilities.Count != Capabilities.Length || !Capabilities.All(token.Capabilities.Contains)) return "能力不符";
        return token.Integrity == LowIntegrity ? null : "不是低完整性";
    }

    /// <summary>Reads the token of a process in this container back, before its first instruction.</summary>
    /// <exception cref="ContainerException">It is not as it has to be, or cannot be read.</exception>
    internal void Require(nint process)
    {
        if (Refusal(Read(process), SidText) is { } why) throw new ContainerException(ContainerFailure.Token, unchecked((int)0x80070005), why);
    }

    private static ContainerToken Read(nint process)
    {
        const uint query = 0x8;
        const int integrityLevel = 25, isAppContainer = 29, capabilities = 30, appContainerSid = 31, size = 1024;
        nint token = 0;
        try
        {
            Check(OpenProcessToken(process, query, &token) != 0);
            var data = stackalloc byte[size];
            uint needed = 0, inside = 0;
            Check(GetTokenInformation(token, isAppContainer, &inside, sizeof(uint), &needed) != 0);
            // TOKEN_APPCONTAINER_INFORMATION is one pointer to the SID, null outside a container.
            Check(GetTokenInformation(token, appContainerSid, data, size, &needed) != 0);
            var sid = *(nint*)data;
            var sidText = sid == 0 ? null : SidString(sid);
            // TOKEN_GROUPS: a number, then SID_AND_ATTRIBUTES, each as wide as two pointers, aligned as a pointer.
            Check(GetTokenInformation(token, capabilities, data, size, &needed) != 0);
            var held = new string[*(uint*)data];
            for (var i = 0; i < held.Length; i++) held[i] = SidString(*(nint*)(data + sizeof(nint) + i * 2 * sizeof(nint)));
            // TOKEN_MANDATORY_LABEL starts with the pointer to the SID.
            Check(GetTokenInformation(token, integrityLevel, data, size, &needed) != 0);
            return new ContainerToken(inside != 0, sidText, held, SidString(*(nint*)data));
        }
        finally
        {
            if (token != 0) CloseHandle(token);
        }
    }

    private static string SidString(nint sid)
    {
        char* text = null;
        Check(ConvertSidToStringSidW(sid, &text) != 0);
        try { return new string(text); }
        finally { LocalFree((nint)text); }
    }

    private static void Check(bool done)
    {
        if (!done) throw new ContainerException(ContainerFailure.Token, Marshal.GetHRForLastWin32Error(), "讀取權限");
    }

    private sealed class WindowsProfiles : IContainerProfiles
    {
        // Any other answer is a failure, also that the profile is there already: a name is used once.
        public nint Create(string name)
        {
            nint sid = 0;
            var result = CreateAppContainerProfile(name, name, name, 0, 0, &sid);
            return result == 0 ? sid : throw new ContainerException(ContainerFailure.Profile, result, "設定檔");
        }

        public nint Derive(string name)
        {
            nint sid = 0;
            var result = DeriveAppContainerSidFromAppContainerName(name, &sid);
            return result == 0 ? sid : throw new ContainerException(ContainerFailure.Profile, result, "識別");
        }

        public string Text(nint sid) => SidString(sid);
        public bool Delete(string name) => DeleteAppContainerProfile(name) == 0;
        public void Free(nint sid) => FreeSid(sid);
    }

    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(string name, string displayName, string description, nint capabilities, uint count, nint* sid);
    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] private static partial int DeleteAppContainerProfile(string name);
    [LibraryImport("userenv", StringMarshalling = StringMarshalling.Utf16)] private static partial int DeriveAppContainerSidFromAppContainerName(string name, nint* sid);
    [LibraryImport("advapi32")] private static partial nint FreeSid(nint sid);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSidToStringSidW(nint sid, char** text);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}

/// <summary>What Windows keeps for a container, so that the order of record and profile can be tested without it.</summary>
internal interface IContainerProfiles
{
    /// <summary>Makes the profile and gives its SID, which <see cref="Free"/> frees.</summary>
    nint Create(string name);
    /// <summary>The SID of the container of this name, whether it has a profile or not. <see cref="Free"/> frees it.</summary>
    nint Derive(string name);
    string Text(nint sid);
    /// <summary>Whether the profile is gone, also when there was none.</summary>
    bool Delete(string name);
    void Free(nint sid);
}

/// <summary>What the token of a started process says.</summary>
internal sealed record ContainerToken(bool IsAppContainer, string? Sid, IReadOnlyList<string> Capabilities, string Integrity);
