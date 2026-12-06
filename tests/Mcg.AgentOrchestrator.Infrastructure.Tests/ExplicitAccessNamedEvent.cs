using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

[SupportedOSPlatform("windows")]
internal static class ExplicitAccessNamedEvent
{
    internal static EventWaitHandle Create(bool initialState, EventResetMode mode, string name, out bool createdNew)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
        var authenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        const EventWaitHandleRights rights = EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify;
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new EventWaitHandleAccessRule(user, rights, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(authenticatedUsers, rights, AccessControlType.Allow));
        return EventWaitHandleAcl.Create(initialState, mode, name, out createdNew, security);
    }
}
