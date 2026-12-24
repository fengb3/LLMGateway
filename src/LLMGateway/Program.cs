using LLMGateway.Configuration;
using LLMGateway.Data;
using LLMGateway.Data.Repositories;
using LLMGateway.Endpoints;
using LLMGateway.Middleware;
using LLMGateway.Models;
using LLMGateway.Reporting;
using LLMGateway.Services;
using LLMGateway.Usage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LLMGateway;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        // No request, payload, SQL or exception details in the default logs.
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        builder.Logging.AddFilter((category, level) =>
            category == "Microsoft.Hosting.Lifetime" && level >= LogLevel.Information);

        // JSON serialization (source-generated)
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
        });

        // Gateway configuration
        builder.Services.Configure<GatewayOptions>(
            builder.Configuration.GetSection(GatewayOptions.SectionName));

        builder.Services.PostConfigure<GatewayOptions>(options => options.LoadAdminKeyFile());
        builder.Services.AddOptions<GatewayOptions>()
            .Validate(o => !o.UsesServerLogin || (o.SubscriptionOnly &&
                Path.IsPathFullyQualified(o.CodexSessionSocket!)),
                "Server login requires subscription-only mode and an absolute CodexSessionSocket path.")
            .ValidateOnStart();

        // Database – EF Core with SQLite
        var dbPath = builder.Configuration["Gateway:DatabasePath"] ?? "gateway.db";
        builder.Services.AddDeviceReporting(dbPath);
        builder.Services.AddSingleton(sp => new UsageStore(dbPath, sp.GetRequiredService<ILogger<UsageStore>>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<UsageStore>());
        builder.Services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite($"Data Source={dbPath}"));
        builder.Services.AddScoped<IProviderRepository, SqliteProviderRepository>();
        builder.Services.AddScoped<IApiKeyRepository, SqliteApiKeyRepository>();
        builder.Services.AddTransient<DatabaseInitializer>();

        // HTTP clients for proxying upstream requests
        builder.Services.AddHttpClient("upstream")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .AddHttpMessageHandler(() => new ProviderErrorHandler())
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(5);
            });

        builder.Services.AddHttpClient("upstream-streaming")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .AddHttpMessageHandler(() => new ProviderErrorHandler())
            .ConfigureHttpClient(client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            });

        // Gateway services
        builder.Services.AddScoped<ProviderRouter>();
        builder.Services.AddScoped<IProviderRouter, RestrictedProviderRouter>();
        builder.Services.AddScoped<ProxyService>();
        builder.Services.AddCodexRelay();

        var app = builder.Build();

        // Initialize database: apply migrations and seed providers from config
        using (var scope = app.Services.CreateScope())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
            var gatewayOptions = scope.ServiceProvider.GetRequiredService<IOptions<GatewayOptions>>().Value;
            var seedProviders = gatewayOptions.Providers
                .Where(p => gatewayOptions.Allows(p.BaseUrl) && gatewayOptions.ValidProviderKey(p.ApiKey))
                .Select(p => new SeedProvider
                {
                    Name = p.Name,
                    BaseUrl = p.BaseUrl,
                    ApiKey = p.ApiKey,
                    Models = p.Models
                })
                .ToList();
            await initializer.InitializeAsync(seedProviders);
        }

        // API key authentication
        app.UseMiddleware<ApiKeyMiddleware>();
        app.UseMiddleware<UsageMiddleware>();

        // ── Health ──────────────────────────────────────────────────────────
        app.MapGet("/health", () => TypedResults.Ok(new HealthResponse()));

        // ── Admin ───────────────────────────────────────────────────────────
        app.MapAdminProviderEndpoints();
        app.MapAdminApiKeyEndpoints();
        app.MapDeviceReporting();
        var serverLogin = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.UsesServerLogin;
        app.MapCodexEndpoints(serverLogin);
        app.MapUsage();

        // ── OpenAI-compatible API ───────────────────────────────────────────
        if (!serverLogin) app.MapModelEndpoints();
        app.MapChatCompletionEndpoints();

        // ── Anthropic-compatible API ────────────────────────────────────────
        app.MapAnthropicMessagesEndpoints();

        app.Run();
    }
}
