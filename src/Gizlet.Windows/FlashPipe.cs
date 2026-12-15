using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Gizlet.Windows;

public static class FlashPipe
{
    const PipeAccessRights Access = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;

    public static NamedPipeServerStream CreateServer(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(identity.User!, Access, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), Access, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, security);
    }

    public static NamedPipeClientStream OpenClient(string name) =>
        new(".", name, Access, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);

    /// <summary>Checks that the named pipe handle is served by <paramref name="processId"/>.</summary>
    public static bool IsServerProcess(SafeHandle pipe, uint processId) =>
        Native.GetNamedPipeServerProcessId(pipe, out var serverPid) && serverPid == processId;
}
