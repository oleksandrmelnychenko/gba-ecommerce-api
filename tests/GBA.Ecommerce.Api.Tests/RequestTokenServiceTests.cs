using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using GBA.Common.Configuration;
using GBA.Common.Helpers;
using GBA.Common.IdentityConfiguration.Entities;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Clients;
using GBA.Domain.EntityHelpers;
using GBA.Domain.IdentityEntities;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Common.ResourceNames;
using GBA.Services.Services.UserManagement;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.Extensions.Localization;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class RequestTokenServiceTests {
    private const string _login = "0000001089";
    private const string _password = "console-password-1089";

    [Fact]
    public async Task Console_created_exact_login_is_not_rebound_to_another_client_with_same_phone() {
        TestContext context = CreateContext();
        UserIdentity consoleIdentity = CreateClientIdentity();
        Client duplicatePhoneClient = new() { NetUid = Guid.NewGuid() };
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(consoleIdentity);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(consoleIdentity, _password))
            .ReturnsAsync(SuccessfulIdentity(consoleIdentity));
        context.ClientRepository
            .Setup(repository => repository.GetClientNetIdByMobileNumber(_login))
            .Returns(duplicatePhoneClient);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentityByNetId(
                duplicatePhoneClient.NetUid.ToString(),
                _password,
                _login))
            .ReturnsAsync(FailedIdentity());
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithRoleAndType(consoleIdentity.NetId))
            .Returns(new Client { NetUid = consoleIdentity.NetId });

        Tuple<bool, string, GBA.Common.IdentityConfiguration.Entities.CompleteAccessToken> result =
            await context.Service.RequestToken(_login, _password);

        Assert.True(result.Item1);
        Assert.NotNull(result.Item3);
        Assert.Equal(consoleIdentity.NetId, result.Item3.UserNetUid);
        AssertSessionBinding(result.Item3);
        context.ClientRepository.Verify(
            repository => repository.GetClientNetIdByMobileNumber(It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task Wrong_password_for_exact_identity_cannot_fall_through_to_duplicate_phone_alias() {
        TestContext context = CreateContext();
        UserIdentity consoleIdentity = CreateClientIdentity();
        Client duplicatePhoneClient = new() { NetUid = Guid.NewGuid() };
        UserIdentity duplicateIdentity = CreateClientIdentity(duplicatePhoneClient.NetUid);
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(consoleIdentity);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(consoleIdentity, "wrong-password"))
            .ReturnsAsync(FailedIdentity());
        context.ClientRepository
            .Setup(repository => repository.GetClientNetIdByMobileNumber(_login))
            .Returns(duplicatePhoneClient);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentityByNetId(
                duplicatePhoneClient.NetUid.ToString(),
                "wrong-password",
                _login))
            .ReturnsAsync(SuccessfulIdentity(duplicateIdentity));

        Tuple<bool, string, GBA.Common.IdentityConfiguration.Entities.CompleteAccessToken> result =
            await context.Service.RequestToken(_login, "wrong-password");

        Assert.False(result.Item1);
        Assert.Null(result.Item3);
        context.ClientRepository.Verify(
            repository => repository.GetClientNetIdByMobileNumber(It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task Client_phone_alias_still_resolves_by_client_net_id_when_no_identity_uses_that_login() {
        TestContext context = CreateContext();
        Client client = new() { NetUid = Guid.NewGuid() };
        UserIdentity identity = CreateClientIdentity(client.NetUid);
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync((UserIdentity)null!);
        context.ClientRepository
            .Setup(repository => repository.GetClientNetIdByMobileNumber(_login))
            .Returns(client);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentityByNetId(
                client.NetUid.ToString(),
                _password,
                _login))
            .ReturnsAsync(SuccessfulIdentity(identity));
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithRoleAndType(identity.NetId))
            .Returns(client);

        Tuple<bool, string, GBA.Common.IdentityConfiguration.Entities.CompleteAccessToken> result =
            await context.Service.RequestToken(_login, _password);

        Assert.True(result.Item1);
        Assert.NotNull(result.Item3);
        Assert.Equal(identity.NetId, result.Item3.UserNetUid);
        AssertSessionBinding(result.Item3);
        context.IdentityRepository.Verify(
            repository => repository.AuthAndGetClaimsIdentityByNetId(
                client.NetUid.ToString(),
                _password,
                _login),
            Times.Once);
    }

    [Fact]
    public async Task A_database_failure_during_login_is_not_reported_as_invalid_credentials() {
        TestContext context = CreateContext();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ThrowsAsync(TestSqlExceptions.Create(-2));

        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() =>
            context.Service.RequestToken(_login, _password));
    }

    [Fact]
    public async Task A_database_failure_during_refresh_is_not_reported_as_an_invalid_refresh_token() {
        TestContext context = CreateContext();
        UserIdentity identity = CreateClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(identity);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(identity, _password))
            .ReturnsAsync(SuccessfulIdentity(identity));
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithRoleAndType(identity.NetId))
            .Returns(new Client { NetUid = identity.NetId });
        string refreshToken = (await context.Service.RequestToken(_login, _password)).Item3.RefreshToken;
        context.UserTokenRepository
            .Setup(repository => repository.GetByUserId(identity.Id))
            .Throws(new TimeoutException("identity store timeout"));

        await Assert.ThrowsAsync<TimeoutException>(() => context.Service.RefreshToken(refreshToken));
    }

    [Fact]
    public async Task An_unreadable_or_unknown_refresh_token_is_still_answered_as_invalid() {
        TestContext context = CreateContext();
        UserIdentity identity = CreateClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(identity);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(identity, _password))
            .ReturnsAsync(SuccessfulIdentity(identity));
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithRoleAndType(identity.NetId))
            .Returns(new Client { NetUid = identity.NetId });
        string refreshToken = (await context.Service.RequestToken(_login, _password)).Item3.RefreshToken;

        Tuple<bool, string, GBA.Common.IdentityConfiguration.Entities.CompleteAccessToken> unreadable =
            await context.Service.RefreshToken("not-a-refresh-token");
        Tuple<bool, string, GBA.Common.IdentityConfiguration.Entities.CompleteAccessToken> unknown =
            await context.Service.RefreshToken(refreshToken);

        Assert.False(unreadable.Item1);
        Assert.Equal("Refresh token invalid", unreadable.Item2);
        Assert.False(unknown.Item1);
        Assert.Equal("Refresh token invalid", unknown.Item2);
    }

    [Fact]
    public async Task A_client_identity_without_a_client_or_workplace_gets_no_session_and_is_told_to_register_again() {
        TestContext context = CreateContext();
        UserIdentity orphan = CreateClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(orphan);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(orphan, _password))
            .ReturnsAsync(SuccessfulIdentity(orphan));
        context.StaleIdentities
            .Setup(service => service.IsStale(orphan))
            .Returns(true);

        Tuple<bool, string, CompleteAccessToken> result =
            await context.Service.RequestToken(_login, _password);

        Assert.False(result.Item1);
        Assert.Null(result.Item3);
        Assert.Equal(SharedResourceNames.CLIENT_ACCOUNT_NOT_FOUND, result.Item2);
        context.UserTokenRepository.Verify(
            repository => repository.Add(It.IsAny<UserToken>()),
            Times.Never);
        context.UserTokenRepository.Verify(
            repository => repository.Update(It.IsAny<UserToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_wrong_password_for_an_orphaned_identity_keeps_the_generic_answer() {
        TestContext context = CreateContext();
        UserIdentity orphan = CreateClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(orphan);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(orphan, "wrong-password"))
            .ReturnsAsync(FailedIdentity());
        context.StaleIdentities
            .Setup(service => service.IsStale(It.IsAny<UserIdentity>()))
            .Returns(true);

        Tuple<bool, string, CompleteAccessToken> result =
            await context.Service.RequestToken(_login, "wrong-password");

        Assert.False(result.Item1);
        Assert.Equal("Invalid credentials", result.Item2);
        context.StaleIdentities.Verify(
            service => service.IsStale(It.IsAny<UserIdentity>()),
            Times.Never);
    }

    [Fact]
    public async Task A_refresh_for_an_identity_that_lost_its_client_is_refused_with_the_register_again_message() {
        TestContext context = CreateContext();
        UserIdentity identity = CreateClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.GetUserName(_login))
            .ReturnsAsync(identity);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentity(identity, _password))
            .ReturnsAsync(SuccessfulIdentity(identity));
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithRoleAndType(identity.NetId))
            .Returns(new Client { NetUid = identity.NetId });
        UserToken stored = new() { Id = 7, UserId = identity.Id };
        context.UserTokenRepository
            .Setup(repository => repository.Add(It.IsAny<UserToken>()))
            .Callback<UserToken>(token => stored.Token = token.Token);
        string refreshToken = (await context.Service.RequestToken(_login, _password)).Item3.RefreshToken;
        context.UserTokenRepository
            .Setup(repository => repository.GetByUserId(identity.Id))
            .Returns(stored);
        context.IdentityRepository
            .Setup(repository => repository.AuthAndGetClaimsIdentityByUserId(identity.Id))
            .ReturnsAsync(new Tuple<ClaimsIdentity, UserIdentity>(SuccessfulIdentity(identity).Item1, identity));
        context.StaleIdentities
            .Setup(service => service.IsStale(identity))
            .Returns(true);

        Tuple<bool, string, CompleteAccessToken> result = await context.Service.RefreshToken(refreshToken);

        Assert.False(result.Item1);
        Assert.Null(result.Item3);
        Assert.Equal(SharedResourceNames.CLIENT_ACCOUNT_NOT_FOUND, result.Item2);
        context.UserTokenRepository.Verify(
            repository => repository.TryReplace(
                It.IsAny<long>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>()),
            Times.Never);
    }

    private static TestContext CreateContext() {
        SecuritySettings.Initialize(new SecuritySettings {
            JwtKey = new string('k', 64),
            JwtIssuer = "tests",
            JwtAudience = "tests",
            PriceEncryptionKey = "GBA_Test_Key_16!",
            PriceEncryptionIV = "GBA_Test_IV__16!",
            CorsOrigins = ["http://localhost"]
        });

        Mock<IDbConnection> clientConnection = new();
        Mock<IDbConnection> identityConnection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(clientConnection.Object);
        connectionFactory
            .Setup(factory => factory.NewIdentitySqlConnection())
            .Returns(identityConnection.Object);

        Mock<IClientRepository> clientRepository = new();
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(clientConnection.Object))
            .Returns(clientRepository.Object);

        Mock<IIdentityRepository> identityRepository = new();
        Mock<IUserTokenRepository> userTokenRepository = new();
        Mock<IIdentityRepositoriesFactory> identityRepositoriesFactory = new();
        identityRepositoriesFactory
            .Setup(factory => factory.NewIdentityRepository())
            .Returns(identityRepository.Object);
        identityRepositoriesFactory
            .Setup(factory => factory.NewUserTokenRepository(identityConnection.Object))
            .Returns(userTokenRepository.Object);

        Mock<IStringLocalizer<SharedResource>> localizer = new();
        localizer
            .Setup(instance => instance[It.IsAny<string>()])
            .Returns((string key) => new LocalizedString(key, key));
        Mock<IStaleClientIdentityService> staleIdentities = new();

        RequestTokenService service = new(
            identityRepositoriesFactory.Object,
            clientRepositoriesFactory.Object,
            connectionFactory.Object,
            localizer.Object,
            staleIdentities.Object);

        return new TestContext(service, identityRepository, clientRepository, userTokenRepository, staleIdentities);
    }

    private static UserIdentity CreateClientIdentity(Guid? netId = null) {
        return new UserIdentity {
            Id = Guid.NewGuid().ToString(),
            UserName = _login,
            NetId = netId ?? Guid.NewGuid(),
            Region = "uk",
            UserType = IdentityUserType.Client
        };
    }

    private static Tuple<ClaimsIdentity, string, UserIdentity> SuccessfulIdentity(UserIdentity user) {
        ClaimsIdentity claims = new(
            new GenericIdentity(user.UserName!, "Token"),
            [new Claim("NetId", user.NetId.ToString())]);
        return new Tuple<ClaimsIdentity, string, UserIdentity>(claims, string.Empty, user);
    }

    private static Tuple<ClaimsIdentity, string, UserIdentity> FailedIdentity() {
        return new Tuple<ClaimsIdentity, string, UserIdentity>(null!, "Invalid credentials", null!);
    }

    private static void AssertSessionBinding(CompleteAccessToken tokens) {
        JwtSecurityToken accessToken = new JwtSecurityTokenHandler().ReadJwtToken(tokens.AccessToken);
        string sessionId = Assert.Single(
            accessToken.Claims,
            claim => claim.Type == RequestTokenService.SessionIdClaimType).Value;
        Assert.True(Guid.TryParseExact(sessionId, "N", out _));

        RefreshToken refreshToken = JsonSerializer.Deserialize<RefreshToken>(
            RequestTokenService.DecryptRefreshToken(tokens.RefreshToken))!;
        Assert.Equal(sessionId, refreshToken.SessionId);
    }

    private sealed record TestContext(
        RequestTokenService Service,
        Mock<IIdentityRepository> IdentityRepository,
        Mock<IClientRepository> ClientRepository,
        Mock<IUserTokenRepository> UserTokenRepository,
        Mock<IStaleClientIdentityService> StaleIdentities);
}
