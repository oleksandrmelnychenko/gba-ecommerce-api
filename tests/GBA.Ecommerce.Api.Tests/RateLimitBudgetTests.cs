using System.Net;
using System.Text;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Offers.Contracts;
using GBA.Services.Services.Orders.Contracts;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class RateLimitBudgetTests {
    [Fact]
    public async Task Sign_in_refresh_sign_up_and_the_email_check_each_have_their_own_budget() {
        await using ShopPipelineHost host = await StartAsync();
        const string visitor = "203.0.113.21";

        Assert.Equal(10, await AllowedAsync(host, visitor, 12, HttpMethod.Post, "usermanagement/token"));
        Assert.Equal(60, await AllowedAsync(host, visitor, 62, HttpMethod.Post, "usermanagement/token/refresh"));
        Assert.Equal(5, await AllowedAsync(host, visitor, 7, HttpMethod.Post, "usermanagement/signup"));
        Assert.Equal(30, await AllowedAsync(host, visitor, 32, HttpMethod.Get, "usermanagement/check/email?email=x"));
    }

    [Fact]
    public async Task Order_totals_have_sixty_requests_a_minute_and_leave_order_placement_its_twenty() {
        await using ShopPipelineHost host = await StartAsync();
        const string visitor = "203.0.113.22";

        Assert.Equal(60, await AllowedAsync(host, visitor, 62, HttpMethod.Post, "orders/calculate"));
        Assert.Equal(20, await AllowedAsync(host, visitor, 22, HttpMethod.Post, "orders/new/quick/invoice"));
    }

    [Fact]
    public async Task Reading_a_guest_basket_does_not_spend_the_order_placement_budget() {
        await using ShopPipelineHost host = await StartAsync();
        const string visitor = "203.0.113.23";
        string basket = $"retail/clients/get?netId={Guid.NewGuid()}";
        string check = $"retail/clients/get/order/item?netId={Guid.NewGuid()}";

        Assert.Equal(20, await AllowedAsync(host, visitor, 22, HttpMethod.Post, "retail/clients/new"));
        Assert.Equal(40, await AllowedAsync(host, visitor, 40, HttpMethod.Get, basket));
        Assert.Equal(40, await AllowedAsync(host, visitor, 40, HttpMethod.Get, check));
    }

    [Fact]
    public async Task Search_routes_allow_six_hundred_requests_a_minute() {
        await using ShopPipelineHost host = await StartAsync();

        Assert.Equal(600, await AllowedAsync(host, "203.0.113.24", 602, HttpMethod.Get, "offers/public/get"));
    }

    [Fact]
    public async Task Every_rate_limit_policy_named_by_a_route_is_registered() {
        string[] names = typeof(Startup).Assembly.GetTypes()
            .SelectMany(type => type.GetCustomAttributes(typeof(EnableRateLimitingAttribute), inherit: true)
                .Concat(type.GetMethods().SelectMany(method =>
                    method.GetCustomAttributes(typeof(EnableRateLimitingAttribute), inherit: true))))
            .Cast<EnableRateLimitingAttribute>()
            .Select(attribute => attribute.PolicyName!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRateLimiter(Startup.ConfigureRateLimiter);
        await using WebApplication application = builder.Build();
        application.UseRateLimiter();
        foreach (string name in names)
            application.MapGet($"/{name}", () => Results.Ok()).RequireRateLimiting(name);
        await application.StartAsync();
        using HttpClient client = new() {
            BaseAddress = new Uri(application.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single())
        };

        Assert.NotEmpty(names);
        foreach (string name in names) {
            using HttpResponseMessage response = await client.GetAsync($"/{name}");
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"policy '{name}' answered {(int)response.StatusCode}");
        }
    }

    private static Task<ShopPipelineHost> StartAsync() {
        Mock<IEmailValidationService> emails = new();
        emails.Setup(service => service.IsEmailValid(It.IsAny<string>())).Returns(false);

        return ShopPipelineHost.StartAsync(services => {
            services.AddScoped(_ => Mock.Of<ISignUpService>());
            services.AddScoped(_ => Mock.Of<IRequestTokenService>());
            services.AddScoped(_ => Mock.Of<IEmailAvailabilityService>());
            services.AddScoped(_ => emails.Object);
            services.AddScoped(_ => Mock.Of<IClientRegistrationTaskService>());
            services.AddScoped(_ => Mock.Of<IOrderService>());
            services.AddScoped(_ => Mock.Of<IOfferService>());
            services.AddScoped(_ => Mock.Of<IClientService>());
            services.AddHttpClient();
        });
    }

    private static async Task<int> AllowedAsync(
        ShopPipelineHost host,
        string visitor,
        int attempts,
        HttpMethod method,
        string route) {
        int allowed = 0;

        for (int attempt = 0; attempt < attempts; attempt++) {
            using HttpResponseMessage response = await host.SendAsync(
                method,
                $"/api/v1/uk/{route}",
                forwardedFor: visitor,
                content: method == HttpMethod.Get ? null : new StringContent("{}", Encoding.UTF8, "application/json"));
            if (response.StatusCode != HttpStatusCode.TooManyRequests) allowed++;
        }

        return allowed;
    }
}
