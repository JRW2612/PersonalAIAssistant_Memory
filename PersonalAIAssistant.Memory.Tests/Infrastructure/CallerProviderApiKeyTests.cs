using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;
using PersonalAIAssistant.Memory.Infrastructure.AI.Gemini;
using PersonalAIAssistant.Memory.Infrastructure.AI.OpenAi;
using Polly;
using Polly.Registry;
using Xunit;

namespace PersonalAIAssistant.Memory.Tests.Infrastructure;

public class CallerProviderApiKeyTests
{
    [Fact]
    public async Task ChatProviders_UseCallerProviderKeysForOutboundRequests()
    {
        HttpRequestMessage? openAiRequest = null;
        var openAiHandler = new StubHttpMessageHandler(req =>
        {
            openAiRequest = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"role":"assistant","content":"ok"}}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        HttpRequestMessage? geminiRequest = null;
        var geminiHandler = new StubHttpMessageHandler(req =>
        {
            geminiRequest = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"candidates":[{"content":{"parts":[{"text":"ok"}]}}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1,"totalTokenCount":2}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("openai"))
            .Returns(new HttpClient(openAiHandler) { BaseAddress = new Uri("https://api.openai.com/v1/") });
        httpFactory.Setup(f => f.CreateClient("gemini"))
            .Returns(new HttpClient(geminiHandler) { BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/") });

        var callerContext = new Mock<IUserContext>();
        callerContext.Setup(u => u.UserId).Returns("caller-1");
        callerContext.Setup(u => u.GetApiKey("openai")).Returns("sk-caller-openai");
        callerContext.Setup(u => u.GetApiKey("gemini")).Returns("caller-gemini-key");
        var options = Options.Create(new AiProviderOptions
        {
            OpenAi = new OpenAiOptions { ApiKey = "sk-server-openai" },
            Gemini = new GeminiOptions { ApiKey = "server-gemini-key" }
        });
        var pipelines = CreateNoOpPipelineProvider();
        var governance = new Mock<IAiGovernanceValidator>();
        governance.Setup(g => g.GetComplianceHeaders()).Returns(new Dictionary<string, string>());

        var openAi = new OpenAiChatProvider(
            httpFactory.Object,
            options,
            pipelines,
            NullLogger<OpenAiChatProvider>.Instance,
            new Mock<IAiMetricsLogger>().Object,
            governance.Object,
            callerContext.Object);
        var gemini = new GeminiChatProvider(
            httpFactory.Object,
            options,
            pipelines,
            NullLogger<GeminiChatProvider>.Instance,
            new Mock<IAiMetricsLogger>().Object,
            governance.Object,
            callerContext.Object);

        (await openAi.GetResponseAsync("hi", CancellationToken.None)).Should().Be("ok");
        (await gemini.GetResponseAsync("hi", CancellationToken.None)).Should().Be("ok");

        openAiRequest!.Headers.Authorization!.Scheme.Should().Be("Bearer");
        openAiRequest.Headers.Authorization.Parameter.Should().Be("sk-caller-openai");
        geminiRequest!.Headers.GetValues("x-goog-api-key").Should().ContainSingle().Which.Should().Be("caller-gemini-key");
    }

    private static ResiliencePipelineProvider<string> CreateNoOpPipelineProvider()
    {
        var registry = new ResiliencePipelineRegistry<string>();
        registry.TryAddBuilder("AiServiceProtection", (builder, _) => { });
        return registry;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
