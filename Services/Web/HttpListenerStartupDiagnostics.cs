using System.Net;
using System.Security.Principal;

namespace RemotePlay;

internal static class HttpListenerStartupDiagnostics
{
    private const int AccessDeniedErrorCode = 5;

    internal static bool IsAccessDenied(HttpListenerException exception) =>
        exception.NativeErrorCode == AccessDeniedErrorCode;

    internal static string GetStartFailureMessage(string scheme, int port, HttpListenerException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!IsAccessDenied(exception))
            return exception.Message;

        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.Name ?? Environment.UserName;
        var reservationPrefix = $"{scheme}://+:{port}/";
        return $"Windows denied access to the listener on {scheme}://+:{port}/. " +
            $"HTTP.sys requires a URL reservation for the current account ({account}). " +
            "The URL reservation must match this listener prefix. " +
            $"Open an elevated Command Prompt and run once: netsh http add urlacl url={reservationPrefix} user=\"{account}\". " +
            "The reservation persists, so RemotePlay does not need to run as administrator afterward.";
    }
}
