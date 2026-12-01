using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using GBA.Common.Configuration;
using GBA.Common.Exceptions.GlobalHandler;
using GBA.Common.ResponseBuilder;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Ecommerce.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace GBA.Ecommerce.Api.Tests;

internal sealed class ShopPipelineHost : IAsyncDisposable {
    public const string DocumentName = "return_form_ua.docx";

    private const string ShopKey = "test-only-shop-signing-key-0123456789abcdef-pipeline";
    private const string ShopIssuer = "GbaShop";
    private const string ShopAudience = "GbaShop";

    private readonly WebApplication _application;
    private readonly string _contentRoot;

    private ShopPipelineHost(WebApplication application, HttpClient client, string contentRoot) {
        _application = application;
        _contentRoot = contentRoot;
        Client = client;
    }

    public HttpClient Client { get; }

    public IReadOnlyList<RouteEndpoint> Endpoints =>
        ((IEndpointRouteBuilder)_application).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

    public static async Task<ShopPipelineHost> StartAsync(Action<IServiceCollection>? configureServices = null) {
        string contentRoot = Path.Combine(Path.GetTempPath(), $"gba-shop-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(contentRoot, "Documents"));
        await File.WriteAllTextAsync(Path.Combine(contentRoot, "Documents", DocumentName), "document");

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            EnvironmentName = "Testing",
            ContentRootPath = contentRoot
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        SecuritySettings security = new() {
            JwtKey = ShopKey,
            JwtIssuer = ShopIssuer,
            JwtAudience = ShopAudience,
            PriceEncryptionKey = "GBA_Test_Key_16!",
            PriceEncryptionIV = "GBA_Test_IV__16!",
            CorsOrigins = ["http://localhost"]
        };

        builder.Services.AddShopAuthentication(
            security,
            GbaServerAuthSettings.Create(new GbaServerAuthSettings(), security));
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(Startup).Assembly)
            .AddJsonOptions(options => {
                options.JsonSerializerOptions.PropertyNamingPolicy = null;
                options.JsonSerializerOptions.DictionaryKeyPolicy = null;
                options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
                options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            });
        builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        builder.Services.AddSignalR();
        builder.Services.AddHealthChecks();
        builder.Services.AddCors(options => options.AddPolicy(
            "CorsPolicy",
            policy => policy.WithOrigins(security.CorsOrigins)));
        builder.Services.AddRateLimiter(ConfigureRateLimiter);
        builder.Services.AddResponseCompression();
        builder.Services.AddRequestDecompression();
        builder.Services.AddResponseCaching();
        builder.Services.AddOutputCache();
        builder.Services.AddScoped<IResponseFactory, ResponseFactory>();
        configureServices?.Invoke(builder.Services);

        WebApplication application = builder.Build();

        Startup startup = (Startup)RuntimeHelpers.GetUninitializedObject(typeof(Startup));
        startup.Configuration = application.Configuration;
        typeof(Startup)
            .GetField("_environment", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(startup, application.Environment);
        startup.Configure(
            application,
            application.Services.GetRequiredService<ILoggerFactory>(),
            new GlobalExceptionFactory(new GlobalExceptionHandler()));

        await application.StartAsync();
        string address = application.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        return new ShopPipelineHost(application, new HttpClient { BaseAddress = new Uri(address) }, contentRoot);
    }

    public static string CustomerToken() {
        DateTime now = DateTime.UtcNow;
        JwtSecurityToken token = new(
            ShopIssuer,
            ShopAudience,
            [
                new Claim("NetId", Guid.NewGuid().ToString()),
                new Claim("role", "ClientUa"),
                new Claim("type", "Client"),
                new Claim("UserName", "tests")
            ],
            now.AddMinutes(-1),
            now.AddMinutes(15),
            new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ShopKey)),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string? token = null,
        string? forwardedFor = null,
        HttpContent? content = null) {
        using HttpRequestMessage request = new(method, path) { Content = content };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (forwardedFor != null) request.Headers.Add("X-Forwarded-For", forwardedFor);

        return await Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync() {
        Client.Dispose();
        await _application.DisposeAsync();
        if (Directory.Exists(_contentRoot)) Directory.Delete(_contentRoot, recursive: true);
    }

    private static void ConfigureRateLimiter(RateLimiterOptions options) {
        foreach (string policyName in typeof(Startup).Assembly.GetTypes()
                     .SelectMany(type => type.GetCustomAttributes<EnableRateLimitingAttribute>()
                         .Concat(type.GetMethods().SelectMany(method => method.GetCustomAttributes<EnableRateLimitingAttribute>())))
                     .Select(attribute => attribute.PolicyName)
                     .OfType<string>()
                     .Distinct(StringComparer.Ordinal))
            options.AddPolicy(policyName, _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter(policyName));
    }
}
