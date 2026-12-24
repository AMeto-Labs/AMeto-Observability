using System.Net;

namespace Ameto.Server;

/// <summary>
/// <c>Ameto:KnownProxies</c>, sorted into what the forwarded-headers middleware takes and what it
/// cannot. The middleware reads two empty lists as "trust every source", so an entry that is not an
/// address has to be kept apart from no entry at all: dropping it would turn a list with a mistake
/// in it into no list.
/// </summary>
internal sealed class TrustedProxies
{
    public List<IPAddress> Addresses { get; } = [];
    public List<IPNetwork> Networks  { get; } = [];

    /// <summary>Entries that are neither an address nor a network, as they were written.</summary>
    public List<string>    Rejected  { get; } = [];

    /// <summary>Some entry can be used, so the middleware has something to check a source against.</summary>
    public bool HasUsableEntry => Addresses.Count > 0 || Networks.Count > 0;

    /// <summary>Nothing was configured: every source is trusted, with a warning at startup.</summary>
    public bool TrustsAnySource => !HasUsableEntry && Rejected.Count == 0;

    /// <summary>Null, which <c>KnownProxies: ~</c> in config.yml can bind to, is no list.</summary>
    public static TrustedProxies Parse(string?[]? configured)
    {
        var proxies = new TrustedProxies();
        foreach (var entry in configured ?? [])
        {
            var value = entry?.Trim();
            if (IPAddress.TryParse(value, out var address))
                proxies.Addresses.Add(address);
            else if (IPNetwork.TryParse(value, out var network))
                proxies.Networks.Add(network);
            else
                proxies.Rejected.Add(entry ?? "");
        }
        return proxies;
    }
}
