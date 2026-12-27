using System.Runtime.Versioning;
using ContainerTry;

[assembly: SupportedOSPlatform("windows")]
// The libraries of Windows come from its own folder.
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

// "probe-files" and "probe-registry" run inside the container, "measure" as a normal user, and the workflow starts the
// elevated one, which only hands on what that one says.
return args switch
{
    ["probe-files", var unrelated, .. var libraries] => Probe.Files(unrelated, libraries),
    ["probe-registry", var key, var expected] => Probe.Registry(key, expected),
    ["measure", var published] => Measure.Run(published),
    [var published, var results] => Measure.AsNormalUser(published, results),
    _ => 2,
};
