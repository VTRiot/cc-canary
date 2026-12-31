using System.IO.Pipes;
using System.Security.Principal;
using CcCanary.Core.Language;

namespace CcCanary.Core.Ipc;

// Who made the pipe a client is connected to. While the service is stopped any process can make a pipe of the same name; a process without
// privilege cannot make one owned by SYSTEM or by Administrators. Both clients ask this before they send a byte or believe one.
public static class PipeOwner
{
    /// <summary>What the person is told when the request was not sent.</summary>
    public static string UntrustedWords => Words.T("繋がった相手が本物の CC Canary ではないかもしれないため、何も送りませんでした。PC を再起動してから、もう一度開いてください。");

    /// <summary>True for the owners the service's pipes can have (LocalSystem's objects are owned by Administrators or by SYSTEM).</summary>
    public static bool IsService(SecurityIdentifier? owner) =>
        owner is not null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    /// <summary>For the tests and the Debug builds of the exes only (nothing in a Release build sets it): pipe names for which a pipe made by
    /// the running account itself is taken too. Never for the product's own names. null = none.</summary>
    internal static Func<string, bool>? OwnAccountAllowed;

    internal static bool Trusts(string pipeName, SecurityIdentifier? owner, SecurityIdentifier? self) =>
        IsService(owner)
        || (owner is not null && self is not null && owner.Equals(self) && !IsProductName(pipeName) && OwnAccountAllowed?.Invoke(pipeName) == true);

    private static bool IsProductName(string name) =>   // pipe names ignore case
        name.Equals(IpcProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase) || name.Equals(AdminProtocol.DefaultPipeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the owner from the connected handle itself (the pipe cannot be swapped under it). Anything that cannot be read is not trusted.</summary>
    internal static bool Check(PipeStream pipe, string pipeName)
    {
        try
        {
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            using var me = WindowsIdentity.GetCurrent();
            return Trusts(pipeName, owner, me.User);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }
}
