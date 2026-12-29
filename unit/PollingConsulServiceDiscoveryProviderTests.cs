using Ocelot.Logging;
using Ocelot.ServiceDiscovery.Providers;
using Ocelot.Values;

namespace Ocelot.Discovery.Consul.UnitTests;

public class PollingConsulServiceDiscoveryProviderTests : UnitTest
{
    private readonly int _delay;
    private readonly List<Service> _services;
    private readonly Mock<IOcelotLoggerFactory> _factory;
    private readonly Mock<IOcelotLogger> _logger;
    private readonly Mock<IServiceDiscoveryProvider> _consulServiceDiscoveryProvider;
    private List<Service> _result;

    public PollingConsulServiceDiscoveryProviderTests()
    {
        _services = [];
        _delay = 1;
        _factory = new Mock<IOcelotLoggerFactory>();
        _logger = new Mock<IOcelotLogger>();
        _factory.Setup(x => x.CreateLogger<PollConsul>()).Returns(_logger.Object);
        _consulServiceDiscoveryProvider = new Mock<IServiceDiscoveryProvider>();
    }

    [Fact]
    public async Task Should_return_service_from_consul()
    {
        // Arrange
        var service = new Service(string.Empty, new ServiceHostAndPort(string.Empty, 0), string.Empty, string.Empty, []);
        GivenConsulReturns(service);

        // Act
        await WhenIGetTheServices(1);

        // Assert
        Assert.Single(_result);
    }

    [Fact]
    public async Task Should_return_service_from_consul_without_delay()
    {
        // Arrange
        var service = new Service(string.Empty, new ServiceHostAndPort(string.Empty, 0), string.Empty, string.Empty, []);
        GivenConsulReturns(service);

        // Act
        await WhenIGetTheServicesWithoutDelay(1);

        // Assert
        Assert.Single(_result);
    }

    private void GivenConsulReturns(Service service)
    {
        _services.Add(service);
        _consulServiceDiscoveryProvider.Setup(x => x.GetAsync()).ReturnsAsync(_services);
    }

    private async Task WhenIGetTheServices(int expected)
    {
        var provider = new PollConsul(_delay, "test", _factory.Object, _consulServiceDiscoveryProvider.Object);
        var result = await Wait.For(3_000).UntilAsync(async (ct) =>
        {
            try
            {
                _result = await provider.GetAsync();
                return _result.Count == expected;
            }
            catch (Exception)
            {
                return false;
            }
        }, CancelMe);
        Assert.True(result);
    }

    private async Task WhenIGetTheServicesWithoutDelay(int expected)
    {
        var provider = new PollConsul(_delay, "test2", _factory.Object, _consulServiceDiscoveryProvider.Object);
        bool result;
        try
        {
            _result = await provider.GetAsync();
            result = _result.Count == expected;
        }
        catch (Exception)
        {
            result = false;
        }

        Assert.True(result);
    }

    [Fact]
    public async Task GetAsync_WhenServicesAvailableAndPollingIntervalNotExpired_ReturnsCachedServices()
    {
        // Arrange: large polling interval so cache never expires during test
        const int largePollingInterval = 600_000; // 10 minutes
        var service = new Service(string.Empty, new ServiceHostAndPort(string.Empty, 0), string.Empty, string.Empty, []);
        GivenConsulReturns(service);
        var provider = new PollConsul(largePollingInterval, "cached-service", _factory.Object, _consulServiceDiscoveryProvider.Object);

        // Act: first call populates the cache
        var firstResult = await provider.GetAsync();

        // Act: second call should use cached result
        _result = await provider.GetAsync();

        // Assert: consul was only queried once
        Assert.Single(_result);
        _consulServiceDiscoveryProvider.Verify(x => x.GetAsync(), Times.Once);
    }

    [Fact]
    public async Task PollConsul_BurstOfFirstRequests_DoesNotStall()
    {
        // Arrange
        var callCount = 0;
        var slowProvider = new Mock<IServiceDiscoveryProvider>();
        slowProvider.Setup(x => x.GetAsync()).Returns(async () =>
        {
            Interlocked.Increment(ref callCount);
            await Task.Delay(500);
            await Task.Yield();
            return [new Service("svc", new ServiceHostAndPort("a", 80), "1", "v", [])];
        });

        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.SetMinThreads(2, 2);
        try
        {
            var poll = new PollConsul(3000, "svc", _factory.Object, slowProvider.Object);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var callers = Enumerable.Range(0, 200)
                .Select(_ => Task.Factory.StartNew(
                    poll.GetAsync,
                    CancellationToken.None,
                    TaskCreationOptions.PreferFairness,
                    TaskScheduler.Default).Unwrap())
                .ToArray();

            var results = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
            Assert.Equal(1, callCount);
            Assert.All(results, list => Assert.Single(list));
        }
        finally
        {
            ThreadPool.SetMinThreads(minWorker, minIo);
        }
    }

    [Fact]
    public async Task GetAsync_WhenConsulReturnsEmptyList_CachesEmptyResultForPollingInterval()
    {
        // Arrange
        const int largePollingInterval = 600_000;
        _consulServiceDiscoveryProvider.Setup(x => x.GetAsync()).ReturnsAsync([]);
        var provider = new PollConsul(largePollingInterval, "empty-service", _factory.Object, _consulServiceDiscoveryProvider.Object);

        // Act
        var first = await provider.GetAsync();
        var second = await provider.GetAsync();

        // Assert
        Assert.Empty(first);
        Assert.Empty(second);
        _consulServiceDiscoveryProvider.Verify(x => x.GetAsync(), Times.Once);
    }

    [Fact]
    public async Task GetAsync_WhenCacheIsStale_ReturnsCachedImmediatelyAndRefreshesInBackground()
    {
        // Arrange
        var initialService = new Service("svc", new ServiceHostAndPort("a", 80), "1", "v1", []);
        var updatedService = new Service("svc", new ServiceHostAndPort("b", 80), "2", "v2", []);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<List<Service>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        _consulServiceDiscoveryProvider.Setup(x => x.GetAsync()).Returns(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult(new List<Service> { initialService });
            }

            refreshStarted.TrySetResult();
            return releaseRefresh.Task;
        });

        var provider = new PollConsul(20, "stale-service", _factory.Object, _consulServiceDiscoveryProvider.Object);
        var first = await provider.GetAsync();
        Assert.Equal("1", Assert.Single(first).Id);

        await Task.Delay(50);

        // Act: stale call returns old value immediately without blocking on slow background refresh
        var staleResult = await provider.GetAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("1", Assert.Single(staleResult).Id);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        releaseRefresh.SetResult([updatedService]);
        var updated = await Wait.For(2_000).UntilAsync(async _ =>
        {
            var current = await provider.GetAsync();
            return current.Count == 1 && current[0].Id == "2";
        }, CancelMe);

        Assert.True(updated);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetAsync_WhenRefreshFails_KeepsPreviousInstancesAndRetriesAtMostOncePerInterval()
    {
        // Arrange
        var initialService = new Service("svc", new ServiceHostAndPort("a", 80), "1", "v1", []);
        var calls = 0;
        var secondCallDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _consulServiceDiscoveryProvider.Setup(x => x.GetAsync()).Returns(async () =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                return [initialService];
            }

            await Task.Yield();
            secondCallDone.TrySetResult();
            throw new InvalidOperationException("Consul unavailable");
        });

        var provider = new PollConsul(500, "resilient-service", _factory.Object, _consulServiceDiscoveryProvider.Object);
        var first = await provider.GetAsync();
        Assert.Single(first);

        await Task.Delay(650);

        // Trigger background refresh that fails
        var duringFailure = await provider.GetAsync();
        Assert.Single(duringFailure);
        await secondCallDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50);

        // Subsequent calls within the 500ms interval keep previous instances without retrying Consul
        var afterFailure1 = await provider.GetAsync();
        var afterFailure2 = await provider.GetAsync();

        Assert.Equal("1", Assert.Single(afterFailure1).Id);
        Assert.Equal("1", Assert.Single(afterFailure2).Id);
        Assert.Equal(2, calls);
    }
}
