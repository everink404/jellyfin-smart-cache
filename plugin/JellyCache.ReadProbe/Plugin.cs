using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace JellyCache.ReadProbe;

public sealed class ProbeConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public string SourcePath { get; set; } = "";
    public string CachePath { get; set; } = "";
    public int ValidationRevision { get; set; }
    public bool AutomaticPrefetch { get; set; }
    public bool PausePrefetch { get; set; }
    public string MediaRoot { get; set; } = "/video";
    public string CacheDirectory { get; set; } = "";
    public long CapacityBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public long MinimumFreeBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public long BytesPerSecond { get; set; } = 8L * 1024 * 1024;
    public string Strategy { get; set; } = "ahead";
    public int Ahead { get; set; } = 2;
}

public sealed class Plugin : BasePlugin<ProbeConfiguration>, IHasWebPages
{
    public static Plugin? Instance { get; private set; }
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => Instance = this;
    public override string Name => "JellyCache single-plugin read test";
    public override Guid Id => new("d9ed3154-82f7-4e4b-9b74-24831fc59d65");
    public override string Description => "Single-plugin cache routing and bounded same-season prefetch test.";
    public IEnumerable<PluginPageInfo> GetPages() => [new()
    {
        Name = "jellycache-read-test", EmbeddedResourcePath = "JellyCache.ReadProbe.Configuration.html"
    }];
}

// Own the raw built-in singleton exactly once, independently of the forwarding decorator.
public sealed class ManagerOwner(IMediaSourceManager manager) : IDisposable
{
    public IMediaSourceManager Manager { get; } = manager;
    public void Dispose() => (Manager as IDisposable)?.Dispose();
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    // Verified against upstream sources: v12.1 (ee91c75e) and v12.4 (83d0d0e7) expose an
    // identical IMediaSourceManager surface and register the same singleton implementation.
    // Anything outside this list keeps the original sources and reports unsupported-registration.
    private static readonly Version[] SupportedControllerAbis =
    [
        new(12, 1, 0, 0),
        new(12, 4, 0, 0)
    ];

    internal static bool IsSupportedControllerAbi(Version? version)
        => version is not null && Array.IndexOf(SupportedControllerAbis, version) >= 0;

    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        var candidates = services.Where(d => d.ServiceType == typeof(IMediaSourceManager)).ToArray();
        var supported = IsSupportedControllerAbi(typeof(IMediaSourceManager).Assembly.GetName().Version)
            && candidates.Length == 1 && candidates[0].Lifetime == ServiceLifetime.Singleton
            && candidates[0].ImplementationType?.FullName == "Emby.Server.Implementations.Library.MediaSourceManager";
        var lifecycle = supported && EncodingRegistration.CanWrap(services);
        services.AddSingleton(new RegistrationResult(supported, lifecycle));
        services.AddSingleton<ProbeState>();
        services.AddHostedService(sp => sp.GetRequiredService<ProbeState>());
        services.AddSingleton<PrefetchAccess>();
        services.AddHttpContextAccessor();
        services.AddSingleton<PrefetchHost>();
        services.AddHostedService(sp => sp.GetRequiredService<PrefetchHost>());
        if (lifecycle)
        {
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, ReadLeaseStartupFilter>();
            EncodingRegistration.Wrap(services);
        }
        if (!supported) return; // Preserve unknown registrations, rather than breaking server startup.
        var original = candidates[0];
        services.Remove(original);
        services.AddSingleton(sp => new ManagerOwner((IMediaSourceManager)
            ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)));
        services.AddSingleton<IMediaSourceManager>(sp => new RoutingManager(
            sp.GetRequiredService<ManagerOwner>().Manager, sp.GetRequiredService<ProbeState>(), sp.GetRequiredService<PrefetchAccess>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
    }
}

public sealed record RegistrationResult(bool Supported, bool LifecycleSupported = false);
