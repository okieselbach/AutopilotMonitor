using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutopilotMonitor.Functions.Functions.Admin;
using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Functions.Services;
using AutopilotMonitor.Functions.Services.Maintenance;
using AutopilotMonitor.Shared.DataAccess;
using AutopilotMonitor.Shared.Models;
using Azure.Core.Serialization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using N = AutopilotMonitor.Shared.Models.MaintenanceTaskNames;

namespace AutopilotMonitor.Functions.Tests.Maintenance;

/// <summary>
/// <c>POST maintenance/trigger</c> (D-460): a valid selection is queued once under the run id the 202 names; a refused
/// selection, an active run and a failed enqueue never answer 202, and only a valid request reaches the queue.
/// </summary>
public class TriggerMaintenanceFunctionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_named_selection_is_queued_under_the_run_id_the_answer_names()
    {
        var h = new Harness();

        var response = await h.PostAsync($"{{\"tasks\":[\"{N.PlatformStats}\",\"{N.AggregateMetrics}\"],\"date\":\"2026-11-30\"}}");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = Json(response);
        var envelope = Assert.Single(h.Queued);
        Assert.Equal(envelope.RunId, body.GetProperty("runId").GetString());
        Assert.Equal(32, envelope.RunId!.Length);
        Assert.Equal(new[] { N.AggregateMetrics, N.PlatformStats }, envelope.Tasks);
        Assert.Equal(new[] { N.AggregateMetrics, N.PlatformStats }, body.GetProperty("tasks").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc), envelope.TargetDate);
        Assert.Equal("2026-11-30", body.GetProperty("targetDate").GetString());
        Assert.Equal("admin@example.com", envelope.TriggeredBy);
        Assert.Equal("admin@example.com", body.GetProperty("triggeredBy").GetString());
    }

    [Fact]
    public async Task No_body_queues_every_task()
    {
        var h = new Harness();

        var response = await h.PostAsync(null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Null(Assert.Single(h.Queued).Tasks);
        Assert.Equal(MaintenanceTaskNames.All, Json(response).GetProperty("tasks").EnumerateArray().Select(t => t.GetString()));
        Assert.False(Json(response).TryGetProperty("targetDate", out _));
    }

    [Theory]
    [InlineData("{\"tasks\":[\"ghostIndexCleanup\"]}")]
    [InlineData("{\"tasks\":[\"usageData\"],\"date\":\"2026-11-30\"}")]
    [InlineData("{\"all\":true,\"date\":\"2026-12-02\"}")]
    [InlineData("{}")]
    [InlineData("{\"tasks\":")]
    public async Task A_refused_selection_answers_400_and_queues_nothing(string body)
    {
        var h = new Harness();

        var response = await h.PostAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(h.Queued);
    }

    [Fact]
    public async Task An_active_run_answers_409_with_retry_after_and_queues_nothing()
    {
        var h = new Harness();
        h.Gate.Setup(g => g.IsRunActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var response = await h.PostAsync("{\"all\":true}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(TriggerMaintenanceFunction.RetryAfterSeconds.ToString(), response.Headers.GetValues("Retry-After").Single());
        Assert.Contains("GET maintenance/tasks", Json(response).GetProperty("hint").GetString());
        Assert.Empty(h.Queued);
    }

    [Fact]
    public async Task A_failed_enqueue_answers_500_never_a_hollow_202()
    {
        var h = new Harness();
        h.Producer.Setup(p => p.EnqueueAsync(It.IsAny<MaintenanceTriggerEnvelope>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("queue down"));

        var response = await h.PostAsync("{\"all\":true}");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    private static JsonElement Json(HttpResponseData response)
    {
        response.Body.Position = 0;
        return JsonDocument.Parse(response.Body).RootElement;
    }

    private sealed class Harness
    {
        public Mock<IMaintenanceTriggerProducer> Producer { get; } = new();
        public Mock<MaintenanceRunGate> Gate { get; }
        public List<MaintenanceTriggerEnvelope> Queued { get; } = new();

        public Harness()
        {
            Producer.Setup(p => p.EnqueueAsync(It.IsAny<MaintenanceTriggerEnvelope>(), It.IsAny<CancellationToken>()))
                .Callback<MaintenanceTriggerEnvelope, CancellationToken>((e, _) => Queued.Add(e))
                .Returns(Task.CompletedTask);

            var opsRepo = Mock.Of<IOpsEventRepository>();
            var adminConfig = new Mock<AdminConfigurationService>(
                Mock.Of<IConfigRepository>(), NullLogger<AdminConfigurationService>.Instance, new MemoryCache(new MemoryCacheOptions()));
            var ops = new OpsEventService(opsRepo, NullLogger<OpsEventService>.Instance, TestNotifications.InertOpsAlertDispatch(adminConfig.Object));
            var lockStore = new Mock<MaintenanceRunLockStore>(new SessionDeletionMaintenanceFunctionTests.MaintenanceBlobStub());
            Gate = new Mock<MaintenanceRunGate>(lockStore.Object, ops, NullLogger<MaintenanceRunGate>.Instance);
            Gate.Setup(g => g.IsRunActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        }

        public async Task<HttpResponseData> PostAsync(string? body)
        {
            var function = new TriggerMaintenanceFunction(NullLogger<TriggerMaintenanceFunction>.Instance, Producer.Object, Gate.Object,
                new TestTimeProvider(Now));
            var context = Context();
            return await function.Run(Request(context, body), context);
        }

        private static FunctionContext Context()
        {
            var services = new ServiceCollection();
            services.AddOptions();
            services.Configure<WorkerOptions>(o => o.Serializer = new JsonObjectSerializer(ApiJsonOptions.Create()));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("upn", "admin@example.com") }, "TestAuth"));

            var context = new Mock<FunctionContext>();
            context.SetupGet(c => c.Items).Returns(new Dictionary<object, object>
            {
                ["CorrelationId"] = "corr-1",
                ["ClaimsPrincipal"] = principal,
            });
            context.SetupGet(c => c.InstanceServices).Returns(services.BuildServiceProvider());
            context.SetupGet(c => c.CancellationToken).Returns(CancellationToken.None);
            return context.Object;
        }

        private static HttpRequestData Request(FunctionContext context, string? body)
        {
            var req = new Mock<HttpRequestData>(context);
            req.SetupGet(r => r.Headers).Returns(new HttpHeadersCollection());
            req.SetupGet(r => r.Body).Returns(new MemoryStream(Encoding.UTF8.GetBytes(body ?? string.Empty)));
            req.Setup(r => r.CreateResponse()).Returns(() => new FakeResponse(context));
            return req.Object;
        }
    }

    private sealed class FakeResponse : HttpResponseData
    {
        public FakeResponse(FunctionContext context) : base(context) { }
        public override HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public override HttpHeadersCollection Headers { get; set; } = new();
        public override Stream Body { get; set; } = new MemoryStream();
        public override HttpCookies Cookies { get; } = new Mock<HttpCookies>().Object;
    }
}
