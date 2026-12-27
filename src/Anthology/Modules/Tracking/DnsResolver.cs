using System.Net;

namespace Anthology.Modules.Tracking;

public interface IDnsResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

internal sealed class SystemDnsResolver : IDnsResolver
{
    public SystemDnsResolver() { }

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        Dns.GetHostAddressesAsync(host, ct);
}
