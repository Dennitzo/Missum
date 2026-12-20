using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class ComputerRoutingContextTests
{
    private const string ModelId = "coding/GLM-Routing-Fixture~context";
    private const int UserLimit = 263_680;
    private const int ModelMaximum = 1_048_576;

    // Observed live: the app prepared GLM with the owner's 263,680-token limit and asked the desktop
    // classifier at the same time; the classifier waited for that 7-minute load and then loaded the
    // model again with its 1,048,576-token maximum.
    [Theory]
    [InlineData(UserLimit, null)] // already resident with exactly this window: no controller call
    [InlineData(131_072, 131_072)]
    [InlineData(0, null)]
    public async Task ClassifierKeepsTheOwnersContextInsteadOfReloadingWithTheModelMaximum(int requested, int? expectedLoad)
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://host.docker.internal:19091");
        using var native = new NativeHandler();
        using var http = new HttpClient(native);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();

        var response = await provider.GetRequiredService<ComputerRoutingService>()
            .ClassifyAsync(new(ModelId, "Erkläre die Klasse Foo.", requested), CancellationToken.None);

        Assert.False(response.UseComputer);
        Assert.Equal(1, native.Generations);
        if (expectedLoad is null) Assert.Empty(native.LoadContexts);
        else Assert.Equal(expectedLoad, Assert.Single(native.LoadContexts));
        Assert.DoesNotContain(ModelMaximum, native.LoadContexts.OfType<int>());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1024)]
    public async Task InvalidContextLimitsAreRejected(int requested)
    {
        using var context = new TestServerContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        using var provider = services.BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetRequiredService<ComputerRoutingService>()
            .ClassifyAsync(new(ModelId, "Prompt", requested), CancellationToken.None));
    }

    private sealed class NativeHandler : HttpMessageHandler
    {
        internal List<int?> LoadContexts { get; } = [];
        internal int Generations { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models")
                return Json(new
                {
                    data = new[]
                    {
                        new
                        {
                            id = ModelId,
                            meta = new { n_ctx_train = ModelMaximum },
                            status = new { value = "loaded" },
                            tags = new[] { "missum-gpu-policy:single-preferred-v1", "missum-vision:projector",
                                "missum-context-train:" + ModelMaximum },
                        },
                    },
                });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = UserLimit } });
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (path == "/models/load")
            {
                using var load = JsonDocument.Parse(body);
                LoadContexts.Add(load.RootElement.TryGetProperty("contextLength", out var limit)
                    && limit.ValueKind == JsonValueKind.Number ? limit.GetInt32() : null);
                return Json(new { success = true });
            }
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return Json(new { status = "resident" });
            if (path == "/v1/chat/completions/input_tokens") return Json(new { input_tokens = 300 });
            if (path == "/v1/chat/completions")
            {
                Generations++;
                return Json(new
                {
                    choices = new[] { new { message = new { content = "{\"useComputer\":false}" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 300, completion_tokens = 8 },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
        };
    }
}
