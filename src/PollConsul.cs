using Ocelot.Logging;
using Ocelot.ServiceDiscovery.Providers;
using Ocelot.Values;

namespace Ocelot.Discovery.Consul;

public sealed class PollConsul : IServiceDiscoveryProvider
{
    private readonly object _refreshSync = new();
    private readonly SemaphoreSlim _refreshSemaphore = new(1, 1);
    private readonly IOcelotLogger _logger;
    private readonly IServiceDiscoveryProvider _consulServiceDiscoveryProvider;
    private readonly int _pollingInterval;

    private long _lastUpdateTicks;
    private volatile List<Service> _services;
    private volatile bool _hasLoaded;
    private Task<List<Service>>? _inFlightRefresh;

    public PollConsul(int pollingInterval, string serviceName, IOcelotLoggerFactory factory,
        IServiceDiscoveryProvider consulServiceDiscoveryProvider)
    {
        _logger = factory.CreateLogger<PollConsul>();
        _consulServiceDiscoveryProvider = consulServiceDiscoveryProvider;
        _pollingInterval = pollingInterval;

        // Initialize by DateTime.MinValue as lowest value.
        // Polling will occur immediately during the first call
        _lastUpdateTicks = DateTime.MinValue.Ticks;

        _services = new List<Service>();
        ServiceName = serviceName;
    }

    public string ServiceName { get; }

    /// <summary>
    /// Gets the services without blocking thread-pool threads.
    /// <para>On first call, concurrent callers share a single refresh task. Once loaded, cached services (including an empty list) are returned immediately and refreshed in the background when stale.</para>
    /// </summary>
    /// <returns>A <see cref="Task{T}" /> with a <see cref="List{Service}" /> result of <see cref="Service" />.</returns>
    public Task<List<Service>> GetAsync()
    {
        if (!_hasLoaded)
        {
            return GetOrStartInitialRefreshAsync();
        }

        if (!IsStale())
        {
            return Task.FromResult(_services);
        }

        TryStartBackgroundRefresh();
        return Task.FromResult(_services);
    }

    private bool IsStale()
    {
        var lastUpdate = new DateTime(Interlocked.Read(ref _lastUpdateTicks), DateTimeKind.Utc);
        return lastUpdate.AddMilliseconds(_pollingInterval) < DateTime.UtcNow;
    }

    private Task<List<Service>> GetOrStartInitialRefreshAsync()
    {
        lock (_refreshSync)
        {
            if (_hasLoaded && !IsStale())
            {
                return Task.FromResult(_services);
            }

            return _inFlightRefresh ??= RefreshAsync();
        }
    }

    private void TryStartBackgroundRefresh()
    {
        lock (_refreshSync)
        {
            if (!IsStale() || _inFlightRefresh is not null)
            {
                return;
            }

            _inFlightRefresh = RefreshAsync();
        }
    }

    private async Task<List<Service>> RefreshAsync()
    {
        await _refreshSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            _logger.LogInformation(() => $"Retrieving new client information for service: {ServiceName}...");
            var services = await _consulServiceDiscoveryProvider.GetAsync().ConfigureAwait(false);
            _services = services ?? [];
            _hasLoaded = true;
            return _services;
        }
        catch (Exception ex)
        {
            _logger.LogError(() => $"Failed to retrieve client information for service: {ServiceName}.", ex);
            _hasLoaded = true;
            return _services;
        }
        finally
        {
            Interlocked.Exchange(ref _lastUpdateTicks, DateTime.UtcNow.Ticks);
            lock (_refreshSync)
            {
                _inFlightRefresh = null;
            }

            _refreshSemaphore.Release();
        }
    }
}
