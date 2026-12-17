using System.Net;
using Xunit;

namespace RemotePlay.Tests;

public sealed class HttpListenerStartupDiagnosticsTests
{
    [Fact]
    public void GetStartFailureMessage_AccessDeniedExplainsUrlReservation()
    {
        var exception = new HttpListenerException(5);

        var message = HttpListenerStartupDiagnostics.GetStartFailureMessage("http", 9090, exception);

        Assert.Contains("HTTP.sys", message);
        Assert.Contains("http://+:9090/", message);
        Assert.Contains("match this listener prefix", message);
        Assert.Contains("netsh http add urlacl url=http://+:9090/", message);
        Assert.Contains("user=", message);
        Assert.Contains("does not need to run as administrator afterward", message);
    }

    [Fact]
    public void GetStartFailureMessage_OtherErrorsPreserveOriginalMessage()
    {
        var exception = new HttpListenerException(183);

        var message = HttpListenerStartupDiagnostics.GetStartFailureMessage("http", 9090, exception);

        Assert.Equal(exception.Message, message);
    }
}
