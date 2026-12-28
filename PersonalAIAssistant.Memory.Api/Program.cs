using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Asp.Versioning;
using Asp.Versioning.ApiExplorer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MongoDB.Driver;
using PersonalAIAssistant.Memory.Api.Extensions;
using PersonalAIAssistant.Memory.Api.Middleware;
using PersonalAIAssistant.Memory.Business.Extensions;
using PersonalAIAssistant.Memory.Core.Interfaces.AI;
using PersonalAIAssistant.Memory.Core.Interfaces.EventSourcing;
using PersonalAIAssistant.Memory.Infrastructure.Extensions;

var builder = WebApplication.CreateBuilder(args);

// Fail-fast validation: Ensure Production environments have valid durable stores, explicit CORS, and HSM/secure secrets
builder.Configuration.ValidateProductionConfiguration(builder.Environment);

// 1. Add Observability (Serilog, OpenTelemetry, Health Checks)
builder.AddObservability();

// 2. Add API Controllers & OpenAPI/Swagger
builder.Services.AddControllers(mvcOptions =>
{
    mvcOptions.OutputFormatters.Insert(0, new PersonalAIAssistant.Memory.Api.Extensions.StreamSystemTextJsonOutputFormatter(
        new System.Text.Json.JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        }));
}).AddJsonOptions(options =>
{
    // Tool/API payloads are allow-list contracts: do not silently ignore unknown parameters.
    options.JsonSerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
    options.ApiVersionReader = new UrlSegmentApiVersionReader();
}).AddMvc().AddApiExplorer(options =>
{
    options.GroupNameFormat = "'v'VVV";
    options.SubstituteApiVersionInUrl = true;
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("meeting-platforms", client => client.Timeout = TimeSpan.FromMinutes(2));
builder.Services.AddScoped<PersonalAIAssistant.Memory.Api.Services.MeetingTranscriptProviderClient>();
builder.Services.AddScoped<PersonalAIAssistant.Memory.Core.Interfaces.Security.IUserContext, PersonalAIAssistant.Memory.Api.Security.HttpUserContext>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Personal AI Assistant — Memory Core API",
        Version = "v1",
        Description = "Enterprise CQRS & Event Sourced Memory Core with Vector Similarity Retrieval, Transparent Encryption, and Multi-Tenancy."
    });
    c.DocInclusionPredicate((documentName, description) => description.GroupName == documentName);

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: \"Bearer {token}\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityDefinition("GeminiApiKey", new OpenApiSecurityScheme
    {
        Description = "Client-provided Gemini API Key ('X-Gemini-Api-Key') supplied dynamically when user logs in.",
        Name = "X-Gemini-Api-Key",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey
    });

    c.AddSecurityDefinition("OpenAiApiKey", new OpenApiSecurityScheme
    {
        Description = "Client-provided OpenAI API Key ('X-OpenAI-Api-Key') for ChatGPT actions and models.",
        Name = "X-OpenAI-Api-Key",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey
    });

    c.AddSecurityDefinition("DeepSeekApiKey", new OpenApiSecurityScheme
    {
        Description = "Client-provided DeepSeek API Key ('X-DeepSeek-Api-Key') for DeepSeek reasoning models.",
        Name = "X-DeepSeek-Api-Key",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        },
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "GeminiApiKey" }
            },
            Array.Empty<string>()
        },
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "OpenAiApiKey" }
            },
            Array.Empty<string>()
        },
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "DeepSeekApiKey" }
            },
            Array.Empty<string>()
        }
    });

    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
});

// 3. Configure JWT Authentication (SEC-02, SEC-06)
var jwtSecret = builder.Configuration["Jwt:SecretKey"]
    ?? throw new InvalidOperationException("JWT signing key 'Jwt:SecretKey' is not configured. Set it via environment variables or user-secrets.");
var jwtIssuer = !string.IsNullOrWhiteSpace(builder.Configuration["Jwt:Issuer"])
    ? builder.Configuration["Jwt:Issuer"]!
    : "PersonalAIAssistant.Memory";
var jwtAudience = !string.IsNullOrWhiteSpace(builder.Configuration["Jwt:Audience"])
    ? builder.Configuration["Jwt:Audience"]!
    : "PersonalAIAssistant.Memory.Api";
var keyBytes = Encoding.UTF8.GetBytes(jwtSecret);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        // SEC-02: Single authoritative signing key sourced exclusively from Jwt:SecretKey
        // configuration (environment variable / Key Vault). No fallback literals permitted.
        IssuerSigningKey = new SymmetricSecurityKey(keyBytes),
        ValidateIssuer = true,
        ValidIssuer = jwtIssuer,
        ValidateAudience = true,
        ValidAudience = jwtAudience,
        ClockSkew = TimeSpan.FromMinutes(2)
    };
});

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// Resource-Based Authorization Handlers
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PersonalAIAssistant.Memory.Api.Security.EmployeeAuthorizationHandler>();
builder.Services.AddHealthChecks().AddCheck<PersonalAIAssistant.Memory.Api.Health.OutboxHealthCheck>("outbox_health", tags: new[] { "ready", "deep" });

// Rate limiting to defend against brute-force and LLM quota exhaustion
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";
        var auditLogger = context.HttpContext.RequestServices.GetService<PersonalAIAssistant.Memory.Core.Interfaces.Security.ISecurityAuditLogger>();
        var user = context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
        auditLogger?.LogRateLimitExceeded(user, context.HttpContext.Request.Path);

        await JsonSerializer.SerializeAsync(context.HttpContext.Response.Body, new
        {
            status = 429,
            title = "Rate Limit Exceeded",
            detail = "Request quota exceeded. Please slow down requests to prevent automated abuse."
        }, cancellationToken: token);
    };

    options.AddPolicy("MemoryWritePolicy", httpContext =>
    {
        var identity = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? httpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "anonymous";
        return RateLimitPartition.GetTokenBucketLimiter(
            identity,
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 20,
                TokensPerPeriod = 20,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true
            });
    });

    options.AddPolicy("MemoryReadPolicy", httpContext =>
    {
        var identity = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                    ?? httpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "anonymous";
        return RateLimitPartition.GetTokenBucketLimiter(
            identity,
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 60,
                TokensPerPeriod = 60,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true
            });
    });

    options.AddPolicy("EnterpriseAuthPolicy", httpContext =>
    {
        var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
        return RateLimitPartition.GetTokenBucketLimiter(
            $"sso:{clientIp}",
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = 10,
                TokensPerPeriod = 10,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true
            });
    });
});

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials();
        }
        else if (builder.Environment.IsDevelopment())
        {
            // Development fallback: allow loopback/localhost origins with credentials
            policy.SetIsOriginAllowed(origin =>
            {
                if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                {
                    return uri.IsLoopback;
                }
                return false;
            })
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials();
        }
        else
        {
            // SEC-05: Production requires explicit, non-wildcard CORS origins.
            // Fall-open AllowAnyOrigin is strictly prohibited. Startup validation in
            // ProductionConfigurationValidator will already have thrown before this point
            // if ASPNETCORE_ENVIRONMENT=Production and no origins are configured.
            // This branch is only reachable in non-Production, non-Development environments
            // (e.g. Staging with incomplete config) — deny all cross-origin in that case.
            policy.SetIsOriginAllowed(_ => false);
        }
    });
});

// 4. Register Infrastructure Services (EF Core PostgreSQL/InMemory, MongoDB/InMemory, Qdrant, MassTransit/RabbitMQ)
// SEC-03: Startup fail-fast enforced by ProductionConfigurationValidator. No dev-credential fallbacks here.
var useInMemory = builder.Configuration.GetValue<bool?>("UseInMemoryStore") ?? true;
var postgresConn = builder.Configuration.GetConnectionString("PostgresReadModel");
var mongoConn = builder.Configuration.GetConnectionString("MongoEventStore") ?? "mongodb://localhost:27017";

builder.Services.AddMemoryInfrastructureServices(
    configureDbContext: options =>
    {
        if (useInMemory)
        {
            options.UseInMemoryDatabase("PersonalAiMemoryReadDb")
                   .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
        }
        else
        {
            options.UseNpgsql(postgresConn);
        }
    },
    mongoConnectionString: mongoConn,
    mongoDatabaseName: "PersonalAiMemoryDb"
);
builder.Services.AddAiProviders(builder.Configuration);

// Bind Outbox options (cleanup retention and interval)
builder.Services.Configure<PersonalAIAssistant.Memory.Infrastructure.Messaging.OutboxOptions>(builder.Configuration.GetSection("Outbox"));

// Bind Agent Tracing options (in-memory buffer + OTLP export)
builder.Services.Configure<PersonalAIAssistant.Memory.Core.Models.AgentTracingOptions>(builder.Configuration.GetSection(PersonalAIAssistant.Memory.Core.Models.AgentTracingOptions.SectionName));
builder.Services.AddSingleton<PersonalAIAssistant.Memory.Core.Interfaces.AI.IAgentTraceRepository, PersonalAIAssistant.Memory.Infrastructure.InMemory.InMemoryAgentTraceRepository>();

if (useInMemory)
{
    builder.Services.AddSingleton<IEventStore, PersonalAIAssistant.Memory.Infrastructure.Mongo.InMemoryEventStore>();
    builder.Services.AddScoped<PersonalAIAssistant.Memory.Core.Interfaces.Messaging.IEventBus, PersonalAIAssistant.Memory.Infrastructure.InMemory.InMemoryEventBus>();
    builder.Services.AddHostedService<PersonalAIAssistant.Memory.Infrastructure.Messaging.InMemoryOutboxDispatcherService>();
    builder.Services.AddSingleton<ISnapshotRepository, PersonalAIAssistant.Memory.Infrastructure.Mongo.InMemorySnapshotRepository>();
    builder.Services.AddSingleton<IVectorMemoryRepository, PersonalAIAssistant.Memory.Infrastructure.InMemory.InMemoryVectorMemoryRepository>();
}
else
{
    // Use EF-based event store for production mode (transactional events + EF outbox)
    builder.Services.AddScoped<IEventStore, PersonalAIAssistant.Memory.Infrastructure.EF.EfEventStore>();
    // Register hosted service that dispatches EF outbox messages to MassTransit (RabbitMQ)
    builder.Services.AddHostedService<PersonalAIAssistant.Memory.Infrastructure.EF.EfOutboxDispatcherService>();
}

// 5. Register Business Layer Services & Pipeline Behaviors (Logging, Validation, Authorization)
builder.Services.AddMemoryBusinessServices(
    configureConsolidation: opts => { opts.BatchSize = 10; opts.PollInterval = TimeSpan.FromMinutes(2); },
    configureSnapshot: opts => { opts.BatchSize = 5; opts.PollInterval = TimeSpan.FromMinutes(5); }
);

var app = builder.Build();

// 6. Middleware Pipeline
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseMiddleware<TraceContextMiddleware>();
app.UseMiddleware<ExceptionHandlingMiddleware>();

if (app.Environment.IsDevelopment() || app.Environment.IsStaging())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Memory Core API v1");
    });
}

app.UseRouting();
app.UseCors("AllowAll");
app.UseRateLimiter();

app.UseAuthentication();
app.UseMiddleware<UserContextMiddleware>();
app.UseAuthorization();

app.UseObservabilityEndpoints();

app.MapGet("/", () => Results.Redirect("/swagger"));
app.MapControllers();

// Outbox health endpoint: reports pending counts and last dispatched times for EF and Mongo outboxes
app.MapGet("/health/outbox", async (IServiceProvider sp) =>
{
    using var scope = sp.CreateScope();

    var efDb = scope.ServiceProvider.GetService(typeof(PersonalAIAssistant.Memory.Infrastructure.EF.EventStoreDbContext)) as PersonalAIAssistant.Memory.Infrastructure.EF.EventStoreDbContext;
    var mongoDb = scope.ServiceProvider.GetService(typeof(IMongoDatabase)) as IMongoDatabase;

    var result = new System.Collections.Generic.Dictionary<string, object?>();

    if (efDb != null)
    {
        try
        {
            var pending = await efDb.OutboxMessages
                .TagWith("UserAction: HealthEndpoint.OutboxPendingCount | User: system | Tenant: system")
                .CountAsync(o => o.DispatchedAt == null);
            var lastDispatched = await efDb.OutboxMessages
                .TagWith("UserAction: HealthEndpoint.OutboxLastDispatched | User: system | Tenant: system")
                .Where(o => o.DispatchedAt != null)
                .OrderByDescending(o => o.DispatchedAt)
                .Select(o => o.DispatchedAt)
                .FirstOrDefaultAsync();
            result["ef"] = new { pending, lastDispatched };
        }
        catch (Exception ex)
        {
            result["ef"] = new { error = ex.Message };
        }
    }

    if (mongoDb != null)
    {
        try
        {
            var coll = mongoDb.GetCollection<PersonalAIAssistant.Memory.Infrastructure.Mongo.OutboxDocument>("outbox");
            var pending = await coll.CountDocumentsAsync(Builders<PersonalAIAssistant.Memory.Infrastructure.Mongo.OutboxDocument>.Filter.Eq(d => d.DispatchedAt, null as DateTime?), cancellationToken: default);
            var last = await coll.Find(Builders<PersonalAIAssistant.Memory.Infrastructure.Mongo.OutboxDocument>.Filter.Ne(d => d.DispatchedAt, null as DateTime?))
                                .SortByDescending(d => d.DispatchedAt)
                                .Limit(1)
                                .Project(d => d.DispatchedAt)
                                .FirstOrDefaultAsync();
            result["mongo"] = new { pending, lastDispatched = last };
        }
        catch (Exception ex)
        {
            result["mongo"] = new { error = ex.Message };
        }
    }

    return Results.Json(result);
});

app.Run();

public partial class Program { }
