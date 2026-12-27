namespace FastRemote.App;

/// <summary>What the program was doing, for the log of errors. The names are written as they are: never one that a person typed.</summary>
internal enum Stage
{
    Window,
    ReadHosts, HostsKeyLocked, HostsKeyMissing, SaveHosts, ExportHosts, ReadImport, ProtectPassword,
    StartRdp, RdpComponent, RdpDisconnected, RdpDisconnectedMore, RdpNoAnswer, RdpEnded, RdpMisbehaved, RdpGrabbedKeyboard,
    StartSsh, SshTerminal,
}
