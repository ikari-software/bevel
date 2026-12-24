using System.Runtime.CompilerServices;
using Bevel.App.Supervision;

namespace Bevel.Taskbar.Tests;

/// <summary>The quit marker and heartbeats live at fixed per-user paths that a running Bevel watches: a
/// test that wrote there could stop or restart the developer's own shell. Move them before any test runs.</summary>
internal static class RuntimeStateIsolation
{
    [ModuleInitializer]
    internal static void Install()
    {
        var root = Path.Combine(Path.GetTempPath(), $"bevel-tests-{Environment.ProcessId}");
        QuitRequest.Dir = root;
        RoleHeartbeatStore.Dir = Path.Combine(root, "health");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}
