using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Tests.Push;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>
/// Builds a <see cref="HealthCheckService"/> wired only with what its outbound probes touch
/// (the HTTP client factory, the probe of the device addresses over that factory, and the
/// configuration); every other dependency is null.
/// </summary>
internal static class HealthProbeFixture
{
    internal static HealthCheckService BuildService(
        IHttpClientFactory factory,
        Dictionary<string, string?>? settings = null,
        ILogger<HealthCheckService>? logger = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();

        return new HealthCheckService(
            logger ?? NullLogger<HealthCheckService>.Instance,
            adminConfigService: null!,
            httpClientFactory: factory,
            metricsReader: null!,
            poisonQueueProbe: null!,
            configuration: config,
            deviceApiProbe: new DeviceApiAvailabilityProbe(
                factory,
                PushDeliveryServiceTests.Telemetry(new PushDeliveryServiceTests.CapturingChannel()),
                NullLogger<DeviceApiAvailabilityProbe>.Instance));
    }
}

/// <summary>A factory whose clients always throw: a probe timeout or a connection failure.</summary>
internal sealed class ThrowingHttpClientFactory : IHttpClientFactory
{
    private readonly Exception _ex;
    public ThrowingHttpClientFactory(Exception ex) => _ex = ex;
    public HttpClient CreateClient(string name) => new(new ThrowingHandler(_ex), disposeHandler: true);

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _ex;
        public ThrowingHandler(Exception ex) => _ex = ex;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _ex;
    }
}
