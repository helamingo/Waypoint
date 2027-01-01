namespace Waypoint.Web;

/// <summary>The remote address of the HTTP/Blazor request currently running. AuditLog uses it when a caller does not
/// pass an explicit address (runtime operations invoked from a circuit), so operation entries carry the client IP.</summary>
public static class AuditClientContext
{
    static readonly AsyncLocal<string?> Address = new();

    public static string? CurrentIp => Address.Value;

    public static IDisposable Use(string? remoteIp)
    {
        string? previous = Address.Value;
        Address.Value = remoteIp;
        return new Scope(previous);
    }

    sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Address.Value = previous;
    }
}
