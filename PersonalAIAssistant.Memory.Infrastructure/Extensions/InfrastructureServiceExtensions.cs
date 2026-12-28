using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.EventSourcing;
using PersonalAIAssistant.Memory.Core.Interfaces.Messaging;
using PersonalAIAssistant.Memory.Core.Interfaces.Persistence;
using PersonalAIAssistant.Memory.Core.Interfaces.Security;
using PersonalAIAssistant.Memory.Core.Interfaces.Safety;
using PersonalAIAssistant.Memory.Core.Models;
using PersonalAIAssistant.Memory.Events;
using PersonalAIAssistant.Memory.Infrastructure.AI;
using PersonalAIAssistant.Memory.Infrastructure.AI.Gemini;
using PersonalAIAssistant.Memory.Infrastructure.AI.Local;
using PersonalAIAssistant.Memory.Infrastructure.AI.Ollama;
using PersonalAIAssistant.Memory.Infrastructure.AI.OpenAi;
using PersonalAIAssistant.Memory.Infrastructure.AI.Teams;
using PersonalAIAssistant.Memory.Infrastructure.Context;
using PersonalAIAssistant.Memory.Infrastructure.Events;
using PersonalAIAssistant.Memory.Infrastructure.InMemory;
using PersonalAIAssistant.Memory.Infrastructure.Messaging;
using PersonalAIAssistant.Memory.Infrastructure.Mongo;
using PersonalAIAssistant.Memory.Infrastructure.Safety;
using PersonalAIAssistant.Memory.Infrastructure.Security;
using PersonalAIAssistant.Memory.Infrastructure.Sql;
using Qdrant.Client;
using StackExchange.Redis;

namespace PersonalAIAssistant.Memory.Infrastructure.Extensions
{
    public static class InfrastructureServiceExtensions
    {
        private static void ConfigureMemoryEventConsumers(
            IRabbitMqReceiveEndpointConfigurator endpoint,
            IRegistrationContext context)
        {
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryAddedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryUpdatedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryCompressedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryConsolidatedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryIndexedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryArchivedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<MemoryDeletedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<SnapshotCreatedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<TemporalFactAssertedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<TemporalFactInvalidatedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<LegalHoldAppliedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<LegalHoldReleasedEvent>>(context);
            endpoint.ConfigureConsumer<MemoryEventConsumer<UserMemoriesPurgedEvent>>(context);
        }

        public static IServiceCollection AddMemoryInfrastructureServices(
            this IServiceCollection services,
            Action<DbContextOptionsBuilder> configureDbContext,
            string mongoConnectionString,
            string mongoDatabaseName = "PersonalAIAssistantMemory")
        {
            // Register Request Timing & 504 Triage services
            services.AddScoped<PersonalAIAssistant.Memory.Core.Diagnostics.IRequestTimingContext, PersonalAIAssistant.Memory.Core.Diagnostics.RequestTimingContext>();
            services.AddSingleton<PersonalAIAssistant.Memory.Core.Diagnostics.ITriage504Classifier, PersonalAIAssistant.Memory.Core.Diagnostics.Triage504Classifier>();

            // Register EF Core Query Tagging & Interceptor
            services.AddScoped<IDbQueryTagger, DbQueryTagger>();
            services.AddScoped<UserActionQueryTaggingInterceptor>();

            // Register EF Core Read Model DbContext & EventStoreDbContext with UserActionQueryTaggingInterceptor
            services.AddDbContext<ReadModelDbContext>((sp, options) =>
            {
                configureDbContext(options);
                var interceptor = sp.GetService<UserActionQueryTaggingInterceptor>();
                if (interceptor != null)
                {
                    options.AddInterceptors(interceptor);
                }
            });
            services.AddDbContext<PersonalAIAssistant.Memory.Infrastructure.EF.EventStoreDbContext>((sp, options) =>
            {
                configureDbContext(options);
                var interceptor = sp.GetService<UserActionQueryTaggingInterceptor>();
                if (interceptor != null)
                {
                    options.AddInterceptors(interceptor);
                }
            });
            services.AddScoped<SqlReadModelRepository>();
            services.AddScoped<IReadModelRepository>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<IEventIdempotencyStore>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<IEmbeddingIndexingStore>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<IProcessingLockStore>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<IRetentionQueryStore>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<ITransactionalReadModelRepository>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<ITemporalFactRepository>(sp => sp.GetRequiredService<SqlReadModelRepository>());
            services.AddScoped<IProviderConnectionRepository, SqlProviderConnectionRepository>();
            services.AddScoped<IWorkloadIdentityRepository, SqlWorkloadIdentityRepository>();
            services.AddScoped<IEmployeeRepository, SqlEmployeeRepository>();
            services.AddScoped<IAccessAssignmentRepository, SqlAccessAssignmentRepository>();
            services.AddSingleton<IExternalAccessClient, DefaultExternalAccessClient>();
            services.AddScoped<AccessAssignmentConsumer>();
            services.AddSingleton<ReconciliationWorker>();
            services.AddHostedService(sp => sp.GetRequiredService<ReconciliationWorker>());

            // Register MongoDB client, Database & Event Store / Snapshot Repository
            services.AddSingleton<IMongoClient>(new MongoClient(mongoConnectionString));
            services.AddSingleton<IMongoDatabase>(sp =>
            {
                var client = sp.GetRequiredService<IMongoClient>();
                return client.GetDatabase(mongoDatabaseName);
            });
            // Register Mongo implementations (kept as fallback)
            services.AddSingleton<MongoEventStore>();
            services.AddSingleton<ISnapshotRepository, MongoSnapshotRepository>();
            // Register outbox cleanup and default options
            services.Configure<OutboxOptions>(options =>
            {
                // defaults are provided by OutboxOptions; callers may override via IConfiguration in Program.cs
            });
            services.AddHostedService<OutboxCleanupService>();

            // Register EF-based event store implementation (scoped) — callers may override IEventStore registration to select provider
            services.AddScoped<PersonalAIAssistant.Memory.Infrastructure.EF.EfEventStore>();

            return services;
        }

        // ─────────────────────────────────────────────────────────────────────
        // AI Providers + Teams Webhook
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Registers pluggable AI providers (built-in local fallback, Gemini, OpenAI, Ollama, Anthropic),
        /// embedding services, and Teams Webhook services.
        /// Supports standard environment variables (AI_PROVIDER, GEMINI_API_KEY, OPENAI_API_KEY,
        /// ANTHROPIC_API_KEY, OLLAMA_BASE_URL / OLLAMA_HOST, OLLAMA_MODEL, OLLAMA_EMBEDDING_MODEL)
        /// in addition to hierarchical AI:* configuration keys.
        /// </summary>
        public static IServiceCollection AddAiProviders(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            // ── Bind strongly-typed options + env-var fallbacks ──────────────
            var resolvedOllamaBaseUrl = NormalizeOllamaBaseUrl(
                FirstNonEmpty(
                    configuration["AI:Ollama:BaseUrl"],
                    configuration["OLLAMA_BASE_URL"],
                    configuration["OLLAMA_HOST"]));

            void ApplyProviderEnvFallbacks(AiProviderOptions opts)
            {
                if (string.IsNullOrWhiteSpace(opts.Default))
                {
                    var envDefault = configuration["AI_PROVIDER"];
                    opts.Default = string.IsNullOrWhiteSpace(envDefault) ? "auto" : envDefault.Trim();
                }
                else if (string.Equals(opts.Default, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    var envDefault = configuration["AI_PROVIDER"];
                    if (!string.IsNullOrWhiteSpace(envDefault)) opts.Default = envDefault.Trim();
                }

                ApplyOpenAiEnvFallbacks(opts.OpenAi);
                ApplyGeminiEnvFallbacks(opts.Gemini);
                ApplyAnthropicEnvFallbacks(opts.Anthropic);
                ApplyOllamaEnvFallbacks(opts.Ollama);
            }

            void ApplyOpenAiEnvFallbacks(OpenAiOptions opts)
            {
                if (!AiProviderOptions.IsUsableApiKey(opts.ApiKey))
                {
                    var envKey = configuration["OPENAI_API_KEY"];
                    if (AiProviderOptions.IsUsableApiKey(envKey)) opts.ApiKey = envKey!.Trim();
                }
                var envModel = configuration["OPENAI_MODEL"];
                if (!string.IsNullOrWhiteSpace(envModel) && string.IsNullOrWhiteSpace(configuration["AI:OpenAi:ConsolidationModel"]))
                {
                    opts.ConsolidationModel = envModel.Trim();
                }
            }

            void ApplyGeminiEnvFallbacks(GeminiOptions opts)
            {
                if (!AiProviderOptions.IsUsableApiKey(opts.ApiKey))
                {
                    var envKey = FirstNonEmpty(configuration["GEMINI_API_KEY"], configuration["GOOGLE_API_KEY"]);
                    if (AiProviderOptions.IsUsableApiKey(envKey)) opts.ApiKey = envKey!.Trim();
                }
                var envModel = configuration["GEMINI_MODEL"];
                if (!string.IsNullOrWhiteSpace(envModel) && string.IsNullOrWhiteSpace(configuration["AI:Gemini:ConsolidationModel"]))
                {
                    opts.ConsolidationModel = envModel.Trim();
                }
            }

            void ApplyAnthropicEnvFallbacks(AnthropicOptions opts)
            {
                if (!AiProviderOptions.IsUsableApiKey(opts.ApiKey))
                {
                    var envKey = configuration["ANTHROPIC_API_KEY"];
                    if (AiProviderOptions.IsUsableApiKey(envKey)) opts.ApiKey = envKey!.Trim();
                }
                var envModel = configuration["ANTHROPIC_MODEL"];
                if (!string.IsNullOrWhiteSpace(envModel) && string.IsNullOrWhiteSpace(configuration["AI:Anthropic:Model"]))
                {
                    opts.Model = envModel.Trim();
                }
            }

            void ApplyOllamaEnvFallbacks(OllamaOptions opts)
            {
                if (string.IsNullOrWhiteSpace(opts.BaseUrl) && !string.IsNullOrWhiteSpace(resolvedOllamaBaseUrl))
                {
                    opts.BaseUrl = resolvedOllamaBaseUrl;
                }
                else if (!string.IsNullOrWhiteSpace(opts.BaseUrl))
                {
                    opts.BaseUrl = NormalizeOllamaBaseUrl(opts.BaseUrl);
                }

                var envModel = configuration["OLLAMA_MODEL"];
                if (!string.IsNullOrWhiteSpace(envModel) && string.IsNullOrWhiteSpace(configuration["AI:Ollama:Model"]))
                {
                    opts.Model = envModel.Trim();
                }

                var envEmbedModel = configuration["OLLAMA_EMBEDDING_MODEL"];
                if (!string.IsNullOrWhiteSpace(envEmbedModel) && string.IsNullOrWhiteSpace(configuration["AI:Ollama:EmbeddingModel"]))
                {
                    opts.EmbeddingModel = envEmbedModel.Trim();
                }
            }

            services.Configure<AiProviderOptions>(configuration.GetSection(AiProviderOptions.SectionName));
            services.PostConfigure<AiProviderOptions>(ApplyProviderEnvFallbacks);
            services.Configure<AiGatewayOptions>(configuration.GetSection(AiGatewayOptions.SectionName));
            services.Configure<MemoryIngestionOptions>(configuration.GetSection(MemoryIngestionOptions.SectionName));
            services.Configure<AutomaticMemoryOptions>(configuration.GetSection(AutomaticMemoryOptions.SectionName));
            services.Configure<AiGovernanceOptions>(configuration.GetSection(AiGovernanceOptions.SectionName));
            services.AddSingleton<IAiGovernanceValidator, CorporateAiGovernanceValidator>();
            services.Configure<OpenAiOptions>(configuration.GetSection(OpenAiOptions.SectionName));
            services.PostConfigure<OpenAiOptions>(ApplyOpenAiEnvFallbacks);
            services.Configure<GeminiOptions>(configuration.GetSection(GeminiOptions.SectionName));
            services.PostConfigure<GeminiOptions>(ApplyGeminiEnvFallbacks);
            services.Configure<AnthropicOptions>(configuration.GetSection(AnthropicOptions.SectionName));
            services.PostConfigure<AnthropicOptions>(ApplyAnthropicEnvFallbacks);
            services.Configure<OllamaOptions>(configuration.GetSection(OllamaOptions.SectionName));
            services.PostConfigure<OllamaOptions>(ApplyOllamaEnvFallbacks);
            services.Configure<LocalAiOptions>(configuration.GetSection(LocalAiOptions.SectionName));
            services.Configure<TeamsOptions>(configuration.GetSection(TeamsOptions.SectionName));
            services.Configure<ProviderConnectionOptions>(configuration.GetSection(ProviderConnectionOptions.SectionName));
            services.Configure<ConversationBufferOptions>(configuration.GetSection(ConversationBufferOptions.SectionName));

            services.Configure<ChunkingOptions>(configuration.GetSection("Chunking"));
            services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.SectionName));
            services.Configure<EncryptionOptions>(configuration.GetSection(EncryptionOptions.SectionName));
            services.Configure<CmekOptions>(configuration.GetSection(CmekOptions.SectionName));
            services.Configure<DlpOptions>(configuration.GetSection(DlpOptions.SectionName));
            services.AddSingleton<IDataLossPreventionService, RuleBasedDlpService>();
            services.Configure<AiThreatOptions>(configuration.GetSection(AiThreatOptions.SectionName));
            services.AddSingleton<IPromptInjectionDetector, PatternBasedPromptInjectionDetector>();
            services.AddSingleton<IUrlSafetyValidator, SsrfUrlValidator>();
            services.AddSingleton<ISecurityAuditLogger, SecurityAuditLogger>();
            services.AddSingleton<IMemoryIngestionSanitizer, MemoryIngestionSanitizer>();
            services.AddSingleton<IToolSchemaValidator, StrictToolSchemaValidator>();

            // Safety Interlocks & Trajectory Evaluation (Physical World Safety Framework)
            services.AddSingleton<IToolInterlockService, ToolInterlockService>();
            services.AddSingleton<ITrajectoryEpisodeRepository, InMemoryTrajectoryEpisodeRepository>();
            services.AddSingleton<ISafetyEvaluationService, SafetyEvaluationService>();

            // Provider clients address the private AI gateway only when it is enabled AND has an internal auth token;
            // otherwise they call official provider endpoints (or configured Ollama URL) directly.
            var gateway = configuration.GetSection(AiGatewayOptions.SectionName).Get<AiGatewayOptions>() ?? new AiGatewayOptions();
            var useGateway = gateway.Enabled
                && !string.IsNullOrWhiteSpace(gateway.InternalAuthToken)
                && Uri.TryCreate(gateway.BaseUrl, UriKind.Absolute, out _);
            Uri? gatewayBaseUrl = useGateway ? new Uri(gateway.BaseUrl) : null;
            var ollamaTimeoutSeconds = Math.Max(5, configuration.GetValue("AI:Ollama:TimeoutSeconds", 60));

            // ── Named HttpClients with Polly Resilience ──────────────────────
            if (useGateway && gatewayBaseUrl is not null)
            {
                services.AddHttpClient("openai", client =>
                {
                    client.BaseAddress = new Uri(gatewayBaseUrl, "openai/");
                    client.Timeout = TimeSpan.FromSeconds(gateway.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-AI-Gateway-Key", gateway.InternalAuthToken);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("gemini", client =>
                {
                    client.BaseAddress = new Uri(gatewayBaseUrl, "google/");
                    client.Timeout = TimeSpan.FromSeconds(gateway.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-AI-Gateway-Key", gateway.InternalAuthToken);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("anthropic", client =>
                {
                    client.BaseAddress = new Uri(gatewayBaseUrl, "anthropic/");
                    client.Timeout = TimeSpan.FromSeconds(gateway.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-AI-Gateway-Key", gateway.InternalAuthToken);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("ollama", client =>
                {
                    client.BaseAddress = new Uri(gatewayBaseUrl, "ollama/");
                    client.Timeout = TimeSpan.FromSeconds(ollamaTimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-AI-Gateway-Key", gateway.InternalAuthToken);
                }).AddStandardResilienceHandler();
            }
            else
            {
                services.AddHttpClient("openai", client =>
                {
                    client.BaseAddress = new Uri("https://api.openai.com/v1/");
                    client.Timeout = TimeSpan.FromSeconds(60);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("gemini", client =>
                {
                    client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/");
                    client.Timeout = TimeSpan.FromSeconds(60);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("anthropic", client =>
                {
                    client.BaseAddress = new Uri("https://api.anthropic.com/v1/");
                    client.Timeout = TimeSpan.FromSeconds(60);
                }).AddStandardResilienceHandler();

                services.AddHttpClient("ollama", client =>
                {
                    if (!string.IsNullOrWhiteSpace(resolvedOllamaBaseUrl)
                        && Uri.TryCreate(resolvedOllamaBaseUrl, UriKind.Absolute, out var ollamaUri))
                    {
                        client.BaseAddress = ollamaUri;
                    }
                    client.Timeout = TimeSpan.FromSeconds(ollamaTimeoutSeconds);
                }).AddStandardResilienceHandler();
            }

            services.AddHttpClient("teams", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).AddStandardResilienceHandler();

            // ── Provider implementations ─────────────────────────────────────
            services.AddScoped<IAIProvider, LocalChatProvider>();
            services.AddScoped<IAIProvider, OpenAiChatProvider>();
            services.AddScoped<IAIProvider, GeminiChatProvider>();
            services.AddScoped<IAIProvider, OllamaChatProvider>();
            services.AddScoped<IAIProvider, PersonalAIAssistant.Memory.Infrastructure.AI.Anthropic.AnthropicChatProvider>();
            services.AddScoped<IAIProviderFactory, AIProviderFactory>();

            // Embeddings and LLM Compression Services (Built-in Local + Ollama + OpenAI/CLIP + Gemini + Router)
            services.AddSingleton<LocalFallbackEmbeddingService>();
            services.AddScoped<OllamaEmbeddingService>();
            services.AddScoped<PersonalAIAssistant.Memory.Infrastructure.AI.OpenAi.OpenAiEmbeddingService>();
            services.AddScoped<PersonalAIAssistant.Memory.Infrastructure.AI.Gemini.GeminiMultimodalEmbeddingService>();
            services.AddScoped<IEmbeddingService, PersonalAIAssistant.Memory.Infrastructure.AI.MultimodalEmbeddingRouter>();
            services.AddScoped<ICompressionService, PersonalAIAssistant.Memory.Infrastructure.AI.LlmCompressionService>();

            // Teams notification sender
            services.AddScoped<INotificationSender, TeamsWebhookSender>();

            // ── Memory features (Chunking, Metrics, Retrieval, Scorer) ───────
            services.AddSingleton<IAiMetricsLogger, AiMetricsLogger>();
            services.AddSingleton<ITextChunker, TextChunker>();
            services.AddSingleton<IRerankingScorer, DefaultRerankingScorer>();
            services.AddScoped<IMemoryRetrievalService, MemoryRetrievalService>();
            
            // ── FIPS 140-2 Level 3 HSM & Cloud Key Vault + Envelope Encryption ──
            services.Configure<PersonalAIAssistant.Memory.Core.Models.Security.HsmOptions>(configuration.GetSection(PersonalAIAssistant.Memory.Core.Models.Security.HsmOptions.SectionName));
            services.Configure<PersonalAIAssistant.Memory.Core.Models.Security.JwtOptions>(configuration.GetSection(PersonalAIAssistant.Memory.Core.Models.Security.JwtOptions.SectionName));
            services.Configure<PersonalAIAssistant.Memory.Core.Models.Security.EnterpriseSsoOptions>(configuration.GetSection(PersonalAIAssistant.Memory.Core.Models.Security.EnterpriseSsoOptions.SectionName));

            services.AddSingleton<PersonalAIAssistant.Memory.Infrastructure.Security.SimulatedFipsHsmKeyVaultService>();
            services.AddHttpClient<PersonalAIAssistant.Memory.Infrastructure.Security.AzureKeyVaultHsmService>();
            services.AddHttpClient<PersonalAIAssistant.Memory.Infrastructure.Security.AwsKmsHsmService>();

            services.AddSingleton<IHsmKeyVaultService>(sp =>
            {
                var hsmOpts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PersonalAIAssistant.Memory.Core.Models.Security.HsmOptions>>().Value;
                if (string.Equals(hsmOpts.Provider, "AzureKeyVaultManagedHsm", StringComparison.OrdinalIgnoreCase))
                {
                    return sp.GetRequiredService<PersonalAIAssistant.Memory.Infrastructure.Security.AzureKeyVaultHsmService>();
                }
                if (string.Equals(hsmOpts.Provider, "AwsKmsHsm", StringComparison.OrdinalIgnoreCase))
                {
                    return sp.GetRequiredService<PersonalAIAssistant.Memory.Infrastructure.Security.AwsKmsHsmService>();
                }
                return sp.GetRequiredService<PersonalAIAssistant.Memory.Infrastructure.Security.SimulatedFipsHsmKeyVaultService>();
            });

            services.AddSingleton<PersonalAIAssistant.Memory.Infrastructure.Security.AesEncryptionService>();
            services.AddSingleton<PersonalAIAssistant.Memory.Infrastructure.Security.AesGcmEncryptionService>();
            services.AddSingleton<IEncryptionService, PersonalAIAssistant.Memory.Infrastructure.Security.HsmEnvelopeEncryptionService>();

            services.AddHttpClient("oidc-discovery", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
            });
            services.AddSingleton<ISamlAssertionReplayCache, PersonalAIAssistant.Memory.Infrastructure.Security.InMemorySamlAssertionReplayCache>();
            services.AddScoped<IEnterpriseIdentityProviderService, PersonalAIAssistant.Memory.Infrastructure.Security.EnterpriseIdentityProviderService>();
            services.AddSingleton<IUiCapabilitiesService, PersonalAIAssistant.Memory.Infrastructure.Security.UiCapabilitiesService>();

            // ── Conversation Buffer & Session Context Builder ────────────────
            var redisConn = configuration.GetConnectionString("Redis");
            if (!configuration.GetValue<bool>("UseInMemoryStore", false) && !string.IsNullOrWhiteSpace(redisConn))
            {
                services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisConn));
                services.AddSingleton<IConversationBuffer, RedisConversationBuffer>();
            }
            else
            {
                services.AddSingleton<IConversationBuffer, InMemoryConversationBuffer>();
            }

            // ── Provider Connections & OAuth BYOK ────────────────────────────
            services.AddSingleton<IOAuthStateManager, OAuthStateManager>();
            services.AddHttpClient<GoogleOAuthProviderHandler>();
            services.AddScoped<IOAuthProviderHandler, GoogleOAuthProviderHandler>();
            services.AddHttpClient("meeting-oauth", client => client.Timeout = TimeSpan.FromSeconds(30));
            services.AddScoped<IOAuthProviderHandler, MicrosoftTeamsOAuthProviderHandler>();
            services.AddScoped<IOAuthProviderHandler, ZoomOAuthProviderHandler>();
            services.AddScoped<IOAuthProviderHandler, GoogleMeetOAuthProviderHandler>();
            services.AddScoped<IProviderTokenService, ProviderTokenService>();
            services.AddScoped<IWorkloadAuthenticationService, WorkloadAuthenticationService>();

            // ── Vector Database (Qdrant:Cloud vs Qdrant:LocalEdge) ───────────
            services.Configure<QdrantOptions>(configuration.GetSection(QdrantOptions.SectionName));
            services.AddSingleton(sp =>
            {
                var qdrantOpts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<QdrantOptions>>().Value;
                if (qdrantOpts.IsCloudMode)
                {
                    return new QdrantClient(host: qdrantOpts.Host, port: qdrantOpts.Port, https: qdrantOpts.Https, apiKey: qdrantOpts.ApiKey);
                }
                return new QdrantClient(host: qdrantOpts.Host, port: qdrantOpts.Port, https: false, apiKey: string.IsNullOrWhiteSpace(qdrantOpts.ApiKey) ? null : qdrantOpts.ApiKey);
            });
            services.AddSingleton<EmbeddedEdgeVectorMemoryRepository>();

            var useInMemory = configuration.GetValue<bool>("UseInMemoryStore", false);
            if (useInMemory)
            {
                services.AddSingleton<IVectorMemoryRepository, PersonalAIAssistant.Memory.Infrastructure.InMemory.InMemoryVectorMemoryRepository>();
            }
            else
            {
                services.AddScoped<IVectorMemoryRepository, QdrantVectorRepository>();
            }

            // ── Message Broker (MassTransit + RabbitMQ) ──────────────────────
            if (!useInMemory)
            {
                services.AddMassTransit(x =>
                {
                    x.AddConsumer<MemoryEventConsumer<MemoryAddedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryUpdatedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryCompressedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryConsolidatedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryIndexedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryArchivedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<MemoryDeletedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<SnapshotCreatedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<TemporalFactAssertedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<TemporalFactInvalidatedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<LegalHoldAppliedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<LegalHoldReleasedEvent>>();
                    x.AddConsumer<MemoryEventConsumer<UserMemoriesPurgedEvent>>();

                    x.UsingRabbitMq((context, cfg) =>
                    {
                        var rabbitHost = configuration["MessageBroker:Host"] ?? "localhost";
                        var rabbitUser = configuration["MessageBroker:Username"] ?? "guest";
                        var rabbitPass = configuration["MessageBroker:Password"] ?? "guest";

                        cfg.Host(rabbitHost, "/", h =>
                        {
                            h.Username(rabbitUser);
                            h.Password(rabbitPass);
                        });

                        for (var partition = 0; partition < MemoryEventPartitioning.PartitionCount; partition++)
                        {
                            cfg.ReceiveEndpoint(MemoryEventPartitioning.GetQueueName(partition), endpoint =>
                            {
                                endpoint.PrefetchCount = 1;
                                endpoint.ConcurrentMessageLimit = 1;
                                endpoint.SingleActiveConsumer = true;
                                endpoint.UseMessageRetry(retry => retry.Exponential(
                                    10,
                                    TimeSpan.FromSeconds(1),
                                    TimeSpan.FromMinutes(1),
                                    TimeSpan.FromSeconds(2)));

                                ConfigureMemoryEventConsumers(endpoint, context);
                            });
                        }
                    });
                });

                services.Configure<MassTransitHostOptions>(options =>
                {
                    options.WaitUntilStarted = false;
                    options.StartTimeout = TimeSpan.FromSeconds(2);
                    options.StopTimeout = TimeSpan.FromSeconds(2);
                });

                // Outbox dispatcher sends persisted events to the message broker (RabbitMQ via MassTransit).
                services.AddHostedService<OutboxDispatcherService>();
            }

            return services;
        }

        private static string? FirstNonEmpty(params string?[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return null;
        }

        private static string NormalizeOllamaBaseUrl(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var trimmed = raw.Trim();
            if (!trimmed.Contains("://", StringComparison.Ordinal))
            {
                trimmed = $"http://{trimmed}";
            }
            return trimmed.EndsWith('/') ? trimmed : $"{trimmed}/";
        }
    }
}
