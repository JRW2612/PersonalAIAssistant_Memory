using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PersonalAIAssistant.Memory.Business.Extensions;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Models;
using PersonalAIAssistant.Memory.Infrastructure.AI;
using PersonalAIAssistant.Memory.Infrastructure.AI.Gemini;
using PersonalAIAssistant.Memory.Infrastructure.AI.Local;
using PersonalAIAssistant.Memory.Infrastructure.AI.Ollama;
using PersonalAIAssistant.Memory.Infrastructure.AI.OpenAi;
using PersonalAIAssistant.Memory.Infrastructure.Extensions;
using Polly;
using Polly.Registry;
using Xunit;

namespace PersonalAIAssistant.Memory.Tests.Infrastructure;

public class PluggableAiProvidersTests
{
    private static Mock<IUserContext> CreateUserContext(string userId = "test-user", string? preferred = null)
    {
        var mock = new Mock<IUserContext>();
        mock.Setup(u => u.UserId).Returns(userId);
        mock.Setup(u => u.PreferredProvider).Returns(preferred);
        mock.Setup(u => u.GetApiKey(It.IsAny<string>())).Returns((string?)null);
        return mock;
    }

    private static Mock<IAiGovernanceValidator> CreateAllowAllGovernance()
    {
        var mock = new Mock<IAiGovernanceValidator>();
        mock.Setup(g => g.GetComplianceHeaders()).Returns(new Dictionary<string, string>());
        return mock;
    }

    private static ResiliencePipelineProvider<string> CreateNoOpPipelineProvider()
    {
        var registry = new ResiliencePipelineRegistry<string>();
        registry.TryAddBuilder("AiServiceProtection", (builder, _) => { });
        return registry;
    }

    private static float CosineSimilarity(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        float dot = 0f, normA = 0f, normB = 0f;
        for (var i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        return dot / (MathF.Sqrt(normA) * MathF.Sqrt(normB));
    }

    [Fact]
    public async Task LocalChatProvider_ConsolidatesAndDeduplicatesFragments()
    {
        var metrics = new Mock<IAiMetricsLogger>();
        var provider = new LocalChatProvider(
            CreateAllowAllGovernance().Object,
            metrics.Object,
            CreateUserContext().Object,
            NullLogger<LocalChatProvider>.Instance);

        var prompt = """
            You are a personal memory assistant.
            Merge the following memory fragments into one coherent, de-duplicated summary.

            Memory fragments:
            User prefers dark mode.
            User prefers dark mode.
            User lives in Pune.
            """;

        var result = await provider.GetResponseAsync(prompt, CancellationToken.None);

        result.Should().Contain("User prefers dark mode.");
        result.Should().Contain("User lives in Pune.");
        result.Split("User prefers dark mode.").Should().HaveCount(2);
        metrics.Verify(m => m.Record(It.Is<AiCallMetrics>(c =>
            c.Provider == "local" && c.WasFallback && c.EstimatedCostUsd == 0.0)), Times.Once);
    }

    [Fact]
    public async Task LocalChatProvider_ExtractsExplicitFactJson_AndRejectsNegationAndUncertainty()
    {
        var provider = new LocalChatProvider(
            CreateAllowAllGovernance().Object,
            new Mock<IAiMetricsLogger>().Object,
            CreateUserContext().Object,
            NullLogger<LocalChatProvider>.Instance);

        var explicitPrompt = "Message JSON string: " + JsonSerializer.Serialize("I prefer green tea.");
        var explicitJson = await provider.GetResponseAsync(explicitPrompt, CancellationToken.None);
        using var doc = JsonDocument.Parse(explicitJson);
        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        doc.RootElement.GetArrayLength().Should().Be(1);
        doc.RootElement[0].GetProperty("object").GetString().Should().Be("green tea");
        doc.RootElement[0].GetProperty("isExplicit").GetBoolean().Should().BeTrue();

        var uncertainPrompt = "Message JSON string: " + JsonSerializer.Serialize("I might prefer green tea.");
        (await provider.GetResponseAsync(uncertainPrompt, CancellationToken.None)).Should().Be("[]");

        var questionPrompt = "Message JSON string: " + JsonSerializer.Serialize("Do I live in Pune?");
        (await provider.GetResponseAsync(questionPrompt, CancellationToken.None)).Should().Be("[]");
    }

    [Fact]
    public async Task LocalFallbackEmbeddingService_ProducesUnitNormalizedCorrelatedVectors()
    {
        var service = new LocalFallbackEmbeddingService();

        var a = await service.GenerateEmbeddingAsync("PostgreSQL database backup strategy", CancellationToken.None);
        var b = await service.GenerateEmbeddingAsync("PostgreSQL database backup plan", CancellationToken.None);
        var c = await service.GenerateEmbeddingAsync("baking chocolate chip cookies recipe", CancellationToken.None);

        a.Provider.Should().Be("LocalFallback");
        a.Vector.Should().HaveCount(1536);
        MathF.Sqrt(a.Vector.Sum(x => x * x)).Should().BeApproximately(1.0f, 0.001f);

        CosineSimilarity(a.Vector, b.Vector).Should().BeGreaterThan(CosineSimilarity(a.Vector, c.Vector));
    }

    [Theory]
    [InlineData("", "", "", "", "local")]
    [InlineData("sk-placeholder-key-for-openai-api", "", "", "", "local")]
    [InlineData("REPLACE-WITH-KEY", "${GEMINI_API_KEY}", "", "", "local")]
    [InlineData("", "real-gemini-key-123", "", "", "gemini")]
    [InlineData("sk-real-openai-key-123", "", "", "", "openai")]
    [InlineData("", "", "http://localhost:11434/", "", "ollama")]
    [InlineData("", "", "", "sk-ant-real-key-123", "anthropic")]
    public void AIProviderFactory_AutoSelectsConfiguredProviderOrFallsBackToLocal(
        string openAiKey,
        string geminiKey,
        string ollamaUrl,
        string anthropicKey,
        string expected)
    {
        var providers = new[] { "local", "gemini", "openai", "ollama", "anthropic" }
            .Select(CreateStubProvider)
            .ToArray();

        var opts = Options.Create(new AiProviderOptions
        {
            Default = "auto",
            OpenAi = new OpenAiOptions { ApiKey = openAiKey },
            Gemini = new GeminiOptions { ApiKey = geminiKey },
            Ollama = new OllamaOptions { BaseUrl = ollamaUrl },
            Anthropic = new AnthropicOptions { ApiKey = anthropicKey }
        });

        var factory = new AIProviderFactory(providers, opts);

        factory.GetProvider().ProviderName.Should().Be(expected);
    }

    [Fact]
    public void AIProviderFactory_RespectsGovernanceAllowlist_AndFallsBackWhenDefaultMissingKey()
    {
        var providers = new[] { "local", "gemini", "openai", "ollama" }
            .Select(CreateStubProvider)
            .ToArray();

        var opts = Options.Create(new AiProviderOptions
        {
            Default = "gemini",
            FallbackToLocal = true,
            Gemini = new GeminiOptions { ApiKey = "" }
        });
        var factory = new AIProviderFactory(providers, opts);
        factory.GetProvider().ProviderName.Should().Be("local");

        var autoOpts = Options.Create(new AiProviderOptions
        {
            Default = "auto",
            Gemini = new GeminiOptions { ApiKey = "real-gemini-key" },
            Ollama = new OllamaOptions { BaseUrl = "http://localhost:11434/" }
        });
        var govOpts = Options.Create(new AiGovernanceOptions { AllowedProviders = ["ollama", "local"] });
        var govFactory = new AIProviderFactory(providers, autoOpts, govOpts);
        govFactory.GetProvider().ProviderName.Should().Be("ollama");

        var act = () => factory.GetProvider("nonexistent");
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task OllamaChatProvider_CallsChatEndpoint_AndRecordsZeroCostMetrics()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            var json = """{"message":{"role":"assistant","content":"Merged summary from Ollama."},"prompt_eval_count":12,"eval_count":6}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("ollama"))
            .Returns(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") });

        var metrics = new Mock<IAiMetricsLogger>();
        var provider = new OllamaChatProvider(
            httpFactory.Object,
            Options.Create(new AiProviderOptions
            {
                Ollama = new OllamaOptions { BaseUrl = "http://localhost:11434/", Model = "llama3.2" }
            }),
            CreateNoOpPipelineProvider(),
            NullLogger<OllamaChatProvider>.Instance,
            metrics.Object,
            CreateAllowAllGovernance().Object,
            CreateUserContext().Object);

        var reply = await provider.GetResponseAsync("hello", CancellationToken.None);

        reply.Should().Be("Merged summary from Ollama.");
        captured!.RequestUri!.ToString().Should().Be("http://localhost:11434/api/chat");
        metrics.Verify(m => m.Record(It.Is<AiCallMetrics>(c =>
            c.Provider == "ollama" && c.Model == "llama3.2" && c.TotalTokens == 18 && c.EstimatedCostUsd == 0.0)), Times.Once);
    }

    [Fact]
    public async Task OllamaEmbeddingService_ReturnsVector_AndFallsBackToLocalOnFailure()
    {
        var okHandler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"embeddings":[[0.1,0.2,0.3]]}""", Encoding.UTF8, "application/json")
            });
        var okFactory = new Mock<IHttpClientFactory>();
        okFactory.Setup(f => f.CreateClient("ollama"))
            .Returns(new HttpClient(okHandler) { BaseAddress = new Uri("http://localhost:11434/") });

        var service = new OllamaEmbeddingService(
            okFactory.Object,
            Options.Create(new AiProviderOptions
            {
                Ollama = new OllamaOptions { BaseUrl = "http://localhost:11434/", EmbeddingModel = "nomic-embed-text" }
            }),
            CreateUserContext().Object,
            NullLogger<OllamaEmbeddingService>.Instance);

        var remote = await service.GenerateEmbeddingAsync("test query", CancellationToken.None);
        remote.Provider.Should().Be("Ollama");
        remote.Vector.Should().Equal(0.1f, 0.2f, 0.3f);

        var failHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var failFactory = new Mock<IHttpClientFactory>();
        failFactory.Setup(f => f.CreateClient("ollama"))
            .Returns(new HttpClient(failHandler) { BaseAddress = new Uri("http://localhost:11434/") });

        var fallbackService = new OllamaEmbeddingService(
            failFactory.Object,
            Options.Create(new AiProviderOptions
            {
                Ollama = new OllamaOptions { BaseUrl = "http://localhost:11434/" }
            }),
            CreateUserContext().Object,
            NullLogger<OllamaEmbeddingService>.Instance);

        var local = await fallbackService.GenerateEmbeddingAsync("test query", CancellationToken.None);
        local.Provider.Should().Be("LocalFallback");
        local.Vector.Should().HaveCount(1536);
    }

    [Fact]
    public async Task OpenAiChatProvider_SendsBearerApiKey_AndRejectsPlaceholderKey()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            captured = req;
            var json = """{"choices":[{"message":{"role":"assistant","content":"ok"}}],"usage":{"prompt_tokens":5,"completion_tokens":1,"total_tokens":6}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("openai"))
            .Returns(new HttpClient(handler) { BaseAddress = new Uri("https://api.openai.com/v1/") });

        var provider = new OpenAiChatProvider(
            httpFactory.Object,
            Options.Create(new AiProviderOptions { OpenAi = new OpenAiOptions { ApiKey = "sk-test-valid-key" } }),
            CreateNoOpPipelineProvider(),
            NullLogger<OpenAiChatProvider>.Instance,
            new Mock<IAiMetricsLogger>().Object,
            CreateAllowAllGovernance().Object,
            CreateUserContext().Object);

        var reply = await provider.GetResponseAsync("hi", CancellationToken.None);

        reply.Should().Be("ok");
        captured!.Headers.Authorization!.Scheme.Should().Be("Bearer");
        captured.Headers.Authorization.Parameter.Should().Be("sk-test-valid-key");

        var placeholderProvider = new OpenAiChatProvider(
            httpFactory.Object,
            Options.Create(new AiProviderOptions { OpenAi = new OpenAiOptions { ApiKey = "sk-placeholder-key-for-openai-api" } }),
            CreateNoOpPipelineProvider(),
            NullLogger<OpenAiChatProvider>.Instance,
            new Mock<IAiMetricsLogger>().Object,
            CreateAllowAllGovernance().Object,
            CreateUserContext().Object);

        var act = () => placeholderProvider.GetResponseAsync("hi", CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*OPENAI_API_KEY*");
    }

    [Theory]
    [InlineData(null, null, null, null, "local")]
    [InlineData("gemini-key-1", null, null, null, "gemini")]
    [InlineData(null, "sk-openai-1", null, null, "openai")]
    [InlineData(null, null, "localhost:11434", null, "ollama")]
    [InlineData("gemini-key-1", "sk-openai-1", null, "local", "local")]
    public void AddAiProviders_BindsStandardEnvVars_AndSelectsExpectedProvider(
        string? geminiKey,
        string? openAiKey,
        string? ollamaHost,
        string? aiProviderOverride,
        string expected)
    {
        var values = new Dictionary<string, string?>();
        if (geminiKey != null) values["GEMINI_API_KEY"] = geminiKey;
        if (openAiKey != null) values["OPENAI_API_KEY"] = openAiKey;
        if (ollamaHost != null) values["OLLAMA_HOST"] = ollamaHost;
        if (aiProviderOverride != null) values["AI_PROVIDER"] = aiProviderOverride;

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IUserContext>(_ => CreateUserContext().Object);
        services.AddMemoryBusinessServices();
        services.AddAiProviders(config);
        services.AddScoped<IProviderTokenService>(_ => new Mock<IProviderTokenService>().Object);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var factory = scope.ServiceProvider.GetRequiredService<IAIProviderFactory>();
        factory.GetProvider().ProviderName.Should().Be(expected);

        if (ollamaHost != null)
        {
            var ollamaOpts = scope.ServiceProvider.GetRequiredService<IOptions<OllamaOptions>>().Value;
            ollamaOpts.BaseUrl.Should().Be("http://localhost:11434/");
        }
    }

    private static IAIProvider CreateStubProvider(string name)
    {
        var mock = new Mock<IAIProvider>();
        mock.Setup(p => p.ProviderName).Returns(name);
        mock.Setup(p => p.GetResponseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"from:{name}");
        return mock.Object;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
            _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
