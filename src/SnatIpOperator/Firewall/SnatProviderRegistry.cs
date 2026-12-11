using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SnatIpOperator.Configuration;
using SnatIpOperator.Firewall.Fake;
using SnatIpOperator.Firewall.UniFi;
using SnatIpOperator.Firewall.VyOS;

namespace SnatIpOperator.Firewall;

public interface ISnatProviderRegistry
{
    bool TryGet(string name, out ISnatProvider provider);

    IReadOnlyCollection<string> Names { get; }
}

/// <summary>
/// Creates the configured providers once and keeps them for the lifetime of the operator.
/// </summary>
public sealed class SnatProviderRegistry(IOptions<SnatOperatorOptions> options, ILoggerFactory loggerFactory) : ISnatProviderRegistry, IDisposable
{
    private readonly ILogger<SnatProviderRegistry> logger = loggerFactory.CreateLogger<SnatProviderRegistry>();
    private readonly ConcurrentDictionary<string, Lazy<ISnatProvider>> providers = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Names => options.Value.Providers.Keys;

    public bool TryGet(string name, out ISnatProvider provider)
    {
        provider = null!;
        if (!options.Value.Providers.TryGetValue(name, out var config))
        {
            return false;
        }

        try
        {
            provider = providers.GetOrAdd(name, _ => new Lazy<ISnatProvider>(() => Create(name, config), LazyThreadSafetyMode.PublicationOnly)).Value;
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or UriFormatException)
        {
            // Do not cache failures: retry on the next attempt (e.g. once the secret is mounted).
            providers.TryRemove(name, out _);
            logger.LogError(exception, "Provider '{Provider}' could not be created", name);
            return false;
        }
    }

    private ISnatProvider Create(string name, ProviderOptions config)
    {
        return config.Type.ToUpperInvariant() switch
        {
            "UNIFI" => new UniFiSnatProvider(name, config.UniFi, loggerFactory.CreateLogger<UniFiSnatProvider>()),
            "VYOS" => new VyOSSnatProvider(name, config.VyOS, loggerFactory.CreateLogger<VyOSSnatProvider>()),
            "INMEMORY" => new InMemorySnatProvider(),
            _ => throw new InvalidOperationException($"Unknown provider type '{config.Type}' for '{name}'."),
        };
    }

    public void Dispose()
    {
        foreach (var lazy in providers.Values)
        {
            if (lazy.IsValueCreated && lazy.Value is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
