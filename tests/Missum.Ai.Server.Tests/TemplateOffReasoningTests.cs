using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Tests;

/// <summary>
/// Qwen4 names its own "no reasoning" value: efforts xhigh, high, low and off, plus enable_thinking.
/// Missum offers that state once as "none" and sends the template's word, never "none" (rejected
/// as an unknown effort) and never "off" with enable_thinking=true (rejected as a conflict).
/// </summary>
public sealed class TemplateOffReasoningTests
{
    // Input validation of the Qwen4-35B-A3B chat template (unsloth GGUF).
    private const string Qwen4Template = """
        {%- set enable_thinking = enable_thinking | default(none) -%}
        {%- if enable_thinking is not none and enable_thinking is not boolean -%}
            {{- raise_exception('Unexpected enable_thinking ' ~ enable_thinking ~ '. Expected true, false or none.') -}}
        {%- endif -%}
        {%- set reasoning_effort = reasoning_effort | default(none) -%}
        {%- if reasoning_effort is not none and reasoning_effort not in ('xhigh', 'high', 'low', 'off') -%}
            {{- raise_exception('Unexpected reasoning effort ' ~ reasoning_effort ~ '.') -}}
        {%- endif -%}
        {%- if enable_thinking is none -%}
            {%- set effort = reasoning_effort if reasoning_effort is not none else 'high' -%}
        {%- elif enable_thinking -%}
            {%- set effort = reasoning_effort if reasoning_effort is not none else 'high' -%}
        {%- else -%}
            {%- set effort = 'off' -%}
        {%- endif -%}
        """;

    [Fact]
    public void TheTemplateOffWordBecomesOneNoneLevel()
    {
        var profile = ModelRuntimeClient.ReadReasoningMetadata(JsonSerializer.SerializeToElement(new { chat_template = Qwen4Template }));
        Assert.NotNull(profile);
        Assert.Equal("llama-native", profile.Family);
        Assert.Equal(["none", "xhigh", "high", "low"], profile.SupportedEfforts);
        Assert.Equal("xhigh", profile.DefaultEffort);
        Assert.Equal("off", profile.DisabledValue);
    }

    [Theory]
    [InlineData("missum-reasoning-levels:none|xhigh|high|low|off")]
    [InlineData("missum-reasoning-levels:none|xhigh|high|low,missum-reasoning-off:off")]
    public void CatalogTagsOfOldAndNewSupervisorsGiveTheSameProfile(string levels)
    {
        var tags = ("missum-reasoning-mode:llama-native," + levels + ",missum-reasoning-default:xhigh").Split(',');
        var profile = ModelRuntimeClient.ReadReasoningMetadata(JsonSerializer.SerializeToElement(new { tags }));
        Assert.NotNull(profile);
        Assert.Equal(["none", "xhigh", "high", "low"], profile.SupportedEfforts);
        Assert.Equal("off", profile.DisabledValue);
        Assert.Equal("xhigh", profile.DefaultEffort);
    }

    [Theory]
    [InlineData("none", "off", false)]
    [InlineData("low", "low", true)]
    [InlineData("xhigh", "xhigh", true)]
    public async Task TheNativeRequestCarriesTheTemplatesOwnValues(string requested, string sent, bool thinking)
    {
        using var handler = new Qwen4RuntimeHandler();
        using var http = new HttpClient(handler);
        using var runtime = new ModelRuntimeClient(http,
            Options.Create(new MissumAiServerOptions { ModelRuntimeUri = new("http://native.test") }),
            NullLogger<ModelRuntimeClient>.Instance);
        var status = await runtime.GetStatusAsync();
        var model = Assert.Single(status.Models, item => item.Id == Qwen4RuntimeHandler.Model && item.Role == "general");
        Assert.Equal(["none", "xhigh", "high", "low"], model.ReasoningEfforts);

        await runtime.CompleteChatAsync(Qwen4RuntimeHandler.Model, [new("user", "Kurz bitte.")], [],
            modelRole: "general", reasoningEffort: requested);

        var body = handler.ChatBody!.Value;
        Assert.Equal(sent, body.GetProperty("reasoning_effort").GetString());
        Assert.Equal(thinking, body.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    private sealed class Qwen4RuntimeHandler : HttpMessageHandler
    {
        internal const string Model = "coding/Qwen4-35B-A3B-UD-Q8_K_XL~fixture";
        private static readonly string[] Tags =
        [
            "missum-context-train:32768", "missum-reasoning-mode:llama-native",
            "missum-reasoning-levels:none|xhigh|high|low", "missum-reasoning-default:xhigh", "missum-reasoning-off:off",
        ];
        internal JsonElement? ChatBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/sessions/prepare" or "/sessions/save") return new(HttpStatusCode.NotFound);
            if (path == "/v1/models") return Json(new { data = new[] { new { id = Model, status = new { value = "loaded" }, tags = Tags } } });
            if (path == "/props") return Json(new { chat_template = Qwen4Template, default_generation_settings = new { n_ctx = 32768 } });
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (path == "/v1/chat/completions/input_tokens") return Json(new { input_tokens = 12 });
            if (path == "/v1/chat/completions")
            {
                ChatBody = body;
                const string frames = "data: {\"choices\":[{\"delta\":{\"content\":\"Fertig\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
            }
            throw new InvalidOperationException(path);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
        };
    }
}
