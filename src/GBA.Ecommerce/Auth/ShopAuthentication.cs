using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using GBA.Common.Configuration;
using GBA.Common.IdentityConfiguration.Policies;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Ecommerce.Controllers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace GBA.Ecommerce.Auth;

public static class ShopAuthenticationSchemes {
    public const string Customer = JwtBearerDefaults.AuthenticationScheme;
    public const string GbaInternal = "GbaInternal";
    public const string CustomerAuthenticationType = "ShopCustomer";
}

public static class ShopIdentityTypes {
    public const string ClaimType = "type";
    public const string Client = "Client";
    public const string Workplace = "Workplace";
    public const string User = "User";

    public static bool IsCustomer(ClaimsIdentity? identity) =>
        identity != null &&
        (identity.HasClaim(ClaimType, Client) || identity.HasClaim(ClaimType, Workplace)) &&
        !identity.HasClaim(ClaimType, User);

    public static bool IsInternalUser(ClaimsIdentity? identity) =>
        identity != null && identity.HasClaim(ClaimType, User);
}

public sealed class InternalAdministratorRequirement : IAuthorizationRequirement {
    public InternalAdministratorRequirement(IEnumerable<string> roles) {
        Roles = roles
            .Select(role => role.Trim())
            .Where(role => role.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyCollection<string> Roles { get; }
}

public sealed class InternalAdministratorAuthorizationHandler : AuthorizationHandler<InternalAdministratorRequirement> {
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        InternalAdministratorRequirement requirement) {
        bool allowed = context.User.Identities.Any(identity =>
            identity.IsAuthenticated &&
            ShopIdentityTypes.IsInternalUser(identity) &&
            requirement.Roles.Any(role => identity.HasClaim(identity.RoleClaimType, role)));

        if (allowed) context.Succeed(requirement);

        return Task.CompletedTask;
    }
}

public sealed class PublicProductRoutes : IApplicationModelConvention {
    private static readonly HashSet<string> _templates = new(StringComparer.OrdinalIgnoreCase) {
        ProductsSegments.SEARCH,
        ProductsSegments.GET_BY_NET_ID,
        ProductsSegments.GET_BY_SLUG,
        ProductsSegments.GET_ANALOGUES_BY_PRODUCT_NET_ID,
        ProductsSegments.GET_COMPONENTS_BY_PRODUCT_NET_ID,
        ProductsSegments.GET_ALL_BY_VENDOR_CODES
    };

    public void Apply(ApplicationModel application) {
        foreach (ControllerModel controller in application.Controllers) {
            if (controller.ControllerType.AsType() != typeof(ProductsController)) continue;

            foreach (ActionModel action in controller.Actions)
            foreach (SelectorModel selector in action.Selectors) {
                if (!IsPublicRead(action, selector)) continue;

                selector.EndpointMetadata.Add(new AllowAnonymousAttribute());
            }
        }
    }

    private static bool IsPublicRead(ActionModel action, SelectorModel selector) {
        string? template = selector.AttributeRouteModel?.Template;
        if (template == null || !_templates.Contains(template)) return false;
        if (action.Attributes.OfType<IAuthorizeData>().Any()) return false;

        string[] methods = selector.ActionConstraints
            .OfType<HttpMethodActionConstraint>()
            .SelectMany(constraint => constraint.HttpMethods)
            .ToArray();

        return methods.Length > 0 && methods.All(HttpMethods.IsGet);
    }
}

public static class ShopAuthentication {
    public static IServiceCollection AddShopAuthentication(
        this IServiceCollection services,
        SecuritySettings security,
        GbaServerAuthSettings gbaServer) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(gbaServer);

        TokenValidationParameters customerParameters = BuildCustomerValidationParameters(security, gbaServer);
        TokenValidationParameters? gbaInternalParameters = BuildGbaInternalValidationParameters(gbaServer);

        var authentication = services.AddAuthentication(options => {
            options.DefaultScheme = ShopAuthenticationSchemes.Customer;
            options.DefaultAuthenticateScheme = ShopAuthenticationSchemes.Customer;
            options.DefaultChallengeScheme = ShopAuthenticationSchemes.Customer;
        }).AddJwtBearer(ShopAuthenticationSchemes.Customer, options => {
            options.TokenValidationParameters = customerParameters;
        });

        List<string> administrativeSchemes = new() { ShopAuthenticationSchemes.Customer };
        if (gbaInternalParameters != null) {
            authentication.AddJwtBearer(ShopAuthenticationSchemes.GbaInternal, options => {
                options.TokenValidationParameters = gbaInternalParameters;
                options.Events = new JwtBearerEvents {
                    OnTokenValidated = context => {
                        if (!ShopIdentityTypes.IsInternalUser(context.Principal?.Identity as ClaimsIdentity)) {
                            context.Fail("Only internal gba-server users are accepted by this scheme.");
                        }

                        return Task.CompletedTask;
                    }
                };
            });
            administrativeSchemes.Add(ShopAuthenticationSchemes.GbaInternal);
        }

        services.AddAuthorization(options => {
            options.DefaultPolicy = new AuthorizationPolicyBuilder(ShopAuthenticationSchemes.Customer)
                .RequireAuthenticatedUser()
                .Build();
            options.FallbackPolicy = options.DefaultPolicy;
            options.AddPolicy(
                DefaultPolicies.ShopAdministrativePolicy,
                BuildAdministrativePolicy(administrativeSchemes, DefaultPolicies.AdministrativeRolesPolicy.Split(',')));
            options.AddPolicy(
                DefaultPolicies.ShopSearchSyncPolicy,
                BuildAdministrativePolicy(
                    administrativeSchemes,
                    DefaultPolicies.AdministrativeRolesPolicy.Split(',').Append(DefaultPolicies.SyncServiceRole)));
            options.AddPolicy(
                DefaultPolicies.ShopAdministratorPolicy,
                BuildAdministrativePolicy(administrativeSchemes, new[] { "Administrator" }));
        });

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAuthorizationHandler, InternalAdministratorAuthorizationHandler>());
        services.Configure<MvcOptions>(options => options.Conventions.Add(new PublicProductRoutes()));

        return services;
    }

    public static AuthorizationPolicy BuildAdministrativePolicy(IEnumerable<string> schemes, IEnumerable<string> roles) =>
        new AuthorizationPolicyBuilder(schemes.ToArray())
            .RequireAuthenticatedUser()
            .AddRequirements(new InternalAdministratorRequirement(roles))
            .Build();

    public static TokenValidationParameters BuildCustomerValidationParameters(
        SecuritySettings security,
        GbaServerAuthSettings gbaServer) =>
        CreateParameters(
            new List<SecurityKey> { new SymmetricSecurityKey(Encoding.UTF8.GetBytes(security.JwtKey.Trim())) },
            security.JwtIssuer.Trim(),
            security.JwtAudience.Trim(),
            SecurityAlgorithms.HmacSha256,
            ShopAuthenticationSchemes.CustomerAuthenticationType);

    public static TokenValidationParameters? BuildGbaInternalValidationParameters(GbaServerAuthSettings gbaServer) {
        if (!gbaServer.IsConfigured) return null;

        return CreateParameters(
            gbaServer.ValidationKeys.Cast<SecurityKey>().ToList(),
            gbaServer.JwtIssuer,
            gbaServer.JwtAudience,
            SecurityAlgorithms.RsaSha256,
            ShopAuthenticationSchemes.GbaInternal);
    }

    private static TokenValidationParameters CreateParameters(
        List<SecurityKey> keys,
        string issuer,
        string audience,
        string algorithm,
        string authenticationType) =>
        new() {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys,
            TryAllIssuerSigningKeys = true,
            ValidateIssuer = true,
            ValidIssuer = issuer,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = new[] { algorithm },
            ClockSkew = TimeSpan.Zero,
            AuthenticationType = authenticationType
        };
}
