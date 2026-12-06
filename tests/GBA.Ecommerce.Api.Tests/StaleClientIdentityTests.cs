using System.Data;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Ecommerce;
using GBA.Domain.EntityHelpers;
using GBA.Domain.IdentityEntities;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Ecommerce.Contracts;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Domain.Repositories.Regions.Contracts;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.UserManagement;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.AspNetCore.Identity;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class StaleClientIdentityTests {
    [Fact]
    public void A_client_identity_with_no_client_and_no_workplace_is_stale() {
        ServiceContext context = CreateServiceContext();

        Assert.True(context.Service.IsStale(ClientIdentity()));
    }

    [Fact]
    public void A_client_identity_that_maps_to_a_client_is_not_stale() {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithoutIncludes(identity.NetId))
            .Returns(new Client { NetUid = identity.NetId, IsActive = false, Deleted = true });

        Assert.False(context.Service.IsStale(identity));
    }

    [Fact]
    public void A_client_identity_that_maps_to_a_workplace_is_not_stale() {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        context.WorkplaceRepository
            .Setup(repository => repository.GetByNetId(identity.NetId))
            .Returns(new Workplace { NetUid = identity.NetId });

        Assert.False(context.Service.IsStale(identity));
    }

    [Theory]
    [InlineData(IdentityUserType.User)]
    [InlineData(IdentityUserType.Workplace)]
    public void Staff_and_workplace_identities_are_never_stale(IdentityUserType userType) {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        identity.UserType = userType;

        Assert.False(context.Service.IsStale(identity));
        context.ConnectionFactory.Verify(factory => factory.NewSqlConnection(), Times.Never);
    }

    [Fact]
    public async Task Removing_a_stale_identity_clears_its_refresh_tokens_and_the_identity() {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        context.IdentityRepository
            .Setup(repository => repository.RemoveUser(identity))
            .ReturnsAsync(IdentityResult.Success);

        Assert.True(await context.Service.TryRemove(identity));
        context.UserTokenRepository.Verify(repository => repository.RemoveByUserId(identity.Id), Times.Once);
        context.IdentityRepository.Verify(repository => repository.RemoveUser(identity), Times.Once);
    }

    [Fact]
    public async Task An_identity_that_maps_to_a_client_is_never_removed() {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        context.ClientRepository
            .Setup(repository => repository.GetByNetIdWithoutIncludes(identity.NetId))
            .Returns(new Client { NetUid = identity.NetId });

        Assert.False(await context.Service.TryRemove(identity));
        context.UserTokenRepository.Verify(repository => repository.RemoveByUserId(It.IsAny<string>()), Times.Never);
        context.IdentityRepository.Verify(repository => repository.RemoveUser(It.IsAny<UserIdentity>()), Times.Never);
    }

    [Fact]
    public async Task A_staff_identity_is_never_removed() {
        ServiceContext context = CreateServiceContext();
        UserIdentity identity = ClientIdentity();
        identity.UserType = IdentityUserType.User;

        Assert.False(await context.Service.TryRemove(identity));
        context.IdentityRepository.Verify(repository => repository.RemoveUser(It.IsAny<UserIdentity>()), Times.Never);
    }

    [Fact]
    public async Task Sign_up_releases_a_stale_identity_that_holds_the_phone_and_then_registers() {
        UserIdentity orphan = ClientIdentity();
        SignUpContext context = CreateSignUpContext();
        context.IdentityRepository
            .Setup(repository => repository.FindByUserName(context.Client.MobileNumber))
            .ReturnsAsync(orphan);
        context.IdentityRepository
            .Setup(repository => repository.FindByEmail(context.Client.EmailAddress))
            .ReturnsAsync(orphan);
        context.StaleIdentities.Setup(service => service.IsStale(orphan)).Returns(true);
        List<string> calls = new();
        context.StaleIdentities
            .Setup(service => service.TryRemove(orphan))
            .Callback(() => calls.Add("remove"))
            .ReturnsAsync(true);
        context.IdentityRepository
            .Setup(repository => repository.CreateUser(It.IsAny<UserIdentity>(), Password, false))
            .Callback(() => calls.Add("create"))
            .ReturnsAsync(new IdentityResponse { Succeeded = true });
        context.IdentityRepository
            .Setup(repository => repository.AddUserRoleAndClaims(It.IsAny<UserIdentity>(), It.IsAny<string>()))
            .ReturnsAsync(IdentityResult.Success);

        Tuple<IdentityResponse, Client> result = await context.Service.SignUp(context.Client, Password, context.RegionNetId);

        Assert.True(result.Item1.Succeeded);
        Assert.Equal(new[] { "remove", "create" }, calls);
        context.StaleIdentities.Verify(service => service.TryRemove(orphan), Times.Once);
    }

    [Fact]
    public async Task Sign_up_removes_nothing_when_the_email_belongs_to_a_live_account() {
        UserIdentity orphanByPhone = ClientIdentity();
        UserIdentity liveByEmail = ClientIdentity();
        SignUpContext context = CreateSignUpContext();
        context.IdentityRepository
            .Setup(repository => repository.FindByUserName(context.Client.MobileNumber))
            .ReturnsAsync(orphanByPhone);
        context.IdentityRepository
            .Setup(repository => repository.FindByEmail(context.Client.EmailAddress))
            .ReturnsAsync(liveByEmail);
        context.StaleIdentities.Setup(service => service.IsStale(orphanByPhone)).Returns(true);
        context.StaleIdentities.Setup(service => service.IsStale(liveByEmail)).Returns(false);
        context.IdentityRepository
            .Setup(repository => repository.CreateUser(It.IsAny<UserIdentity>(), Password, false))
            .ReturnsAsync(new IdentityResponse { Succeeded = false });

        Tuple<IdentityResponse, Client> result = await context.Service.SignUp(context.Client, Password, context.RegionNetId);

        Assert.False(result.Item1.Succeeded);
        context.StaleIdentities.Verify(service => service.TryRemove(It.IsAny<UserIdentity>()), Times.Never);
    }

    [Fact]
    public async Task Sign_up_leaves_a_live_account_with_the_same_phone_alone() {
        UserIdentity live = ClientIdentity();
        SignUpContext context = CreateSignUpContext();
        context.IdentityRepository
            .Setup(repository => repository.FindByUserName(context.Client.MobileNumber))
            .ReturnsAsync(live);
        context.IdentityRepository
            .Setup(repository => repository.CreateUser(It.IsAny<UserIdentity>(), Password, false))
            .ReturnsAsync(new IdentityResponse { Succeeded = false });

        await context.Service.SignUp(context.Client, Password, context.RegionNetId);

        context.StaleIdentities.Verify(service => service.TryRemove(It.IsAny<UserIdentity>()), Times.Never);
    }

    [Fact]
    public async Task An_email_held_only_by_a_stale_identity_is_reported_as_available() {
        UserIdentity orphan = ClientIdentity();
        Mock<IIdentityRepository> identityRepository = new();
        identityRepository
            .Setup(repository => repository.IsEmailAvailableAsync("old@example.com"))
            .ReturnsAsync(new IdentityResponse { Succeeded = false });
        identityRepository
            .Setup(repository => repository.FindByEmail("old@example.com"))
            .ReturnsAsync(orphan);
        Mock<IStaleClientIdentityService> staleIdentities = new();
        staleIdentities.Setup(service => service.IsStale(orphan)).Returns(true);

        IdentityResponse result = await CreateEmailAvailability(identityRepository, staleIdentities)
            .IsEmailAvailableAsync("old@example.com");

        Assert.True(result.Succeeded);
        staleIdentities.Verify(service => service.TryRemove(It.IsAny<UserIdentity>()), Times.Never);
    }

    [Fact]
    public async Task An_email_held_by_a_live_account_stays_unavailable() {
        UserIdentity live = ClientIdentity();
        IdentityResponse taken = new() { Succeeded = false };
        taken.Errors.Add(new ErrorItem { Code = "EmailExist", Description = "taken" });
        Mock<IIdentityRepository> identityRepository = new();
        identityRepository
            .Setup(repository => repository.IsEmailAvailableAsync("live@example.com"))
            .ReturnsAsync(taken);
        identityRepository
            .Setup(repository => repository.FindByEmail("live@example.com"))
            .ReturnsAsync(live);

        IdentityResponse result = await CreateEmailAvailability(identityRepository, new Mock<IStaleClientIdentityService>())
            .IsEmailAvailableAsync("live@example.com");

        Assert.Same(taken, result);
    }

    private const string Password = "StrongPassword!2026";

    private static UserIdentity ClientIdentity() {
        return new UserIdentity {
            Id = Guid.NewGuid().ToString(),
            UserName = "0960000000",
            NetId = Guid.NewGuid(),
            UserType = IdentityUserType.Client
        };
    }

    private static EmailAvailabilityService CreateEmailAvailability(
        Mock<IIdentityRepository> identityRepository,
        Mock<IStaleClientIdentityService> staleIdentities) {
        Mock<IIdentityRepositoriesFactory> identityRepositoriesFactory = new();
        identityRepositoriesFactory
            .Setup(factory => factory.NewIdentityRepository())
            .Returns(identityRepository.Object);
        return new EmailAvailabilityService(identityRepositoriesFactory.Object, staleIdentities.Object);
    }

    private static ServiceContext CreateServiceContext() {
        Mock<IDbConnection> connection = new();
        Mock<IDbConnection> identityConnection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory.Setup(factory => factory.NewSqlConnection()).Returns(connection.Object);
        connectionFactory.Setup(factory => factory.NewIdentitySqlConnection()).Returns(identityConnection.Object);

        Mock<IClientRepository> clientRepository = new();
        Mock<IWorkplaceRepository> workplaceRepository = new();
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);
        clientRepositoriesFactory
            .Setup(factory => factory.NewWorkplaceRepository(connection.Object))
            .Returns(workplaceRepository.Object);

        Mock<IIdentityRepository> identityRepository = new();
        Mock<IUserTokenRepository> userTokenRepository = new();
        Mock<IIdentityRepositoriesFactory> identityRepositoriesFactory = new();
        identityRepositoriesFactory
            .Setup(factory => factory.NewIdentityRepository())
            .Returns(identityRepository.Object);
        identityRepositoriesFactory
            .Setup(factory => factory.NewUserTokenRepository(identityConnection.Object))
            .Returns(userTokenRepository.Object);

        return new ServiceContext(
            new StaleClientIdentityService(
                connectionFactory.Object,
                clientRepositoriesFactory.Object,
                identityRepositoriesFactory.Object),
            connectionFactory,
            clientRepository,
            workplaceRepository,
            identityRepository,
            userTokenRepository);
    }

    private static SignUpContext CreateSignUpContext() {
        const long clientId = 77;
        Guid regionNetId = Guid.NewGuid();
        Client client = new() {
            NetUid = Guid.NewGuid(),
            EmailAddress = "returning@example.com",
            MobileNumber = "0960000000"
        };

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory.Setup(factory => factory.NewSqlConnection()).Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository.Setup(repository => repository.Add(client)).Returns(clientId);
        clientRepository.Setup(repository => repository.GetById(clientId)).Returns(client);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientInRoleRepository(connection.Object))
            .Returns(Mock.Of<IClientInRoleRepository>());

        Mock<IIdentityRepository> identityRepository = new();
        Mock<IIdentityRepositoriesFactory> identityRepositoriesFactory = new();
        identityRepositoriesFactory
            .Setup(factory => factory.NewIdentityRepository())
            .Returns(identityRepository.Object);

        Mock<IEcommerceRegionRepository> ecommerceRegionRepository = new();
        ecommerceRegionRepository
            .Setup(repository => repository.GetByNetId(regionNetId))
            .Returns(new EcommerceRegion { IsLocalPayment = true });
        Mock<IEcommerceAdminPanelRepositoriesFactory> ecommerceRepositoriesFactory = new();
        ecommerceRepositoriesFactory
            .Setup(factory => factory.NewEcommerceRegionRepository(connection.Object))
            .Returns(ecommerceRegionRepository.Object);

        Mock<IClientAgreementService> agreementService = new();
        agreementService
            .Setup(service => service.EnsureDefaultAgreementTemplateAvailable())
            .Returns(Task.CompletedTask);
        agreementService
            .Setup(service => service.AddDefaultAgreementForClient(It.IsAny<Client>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        Mock<IStaleClientIdentityService> staleIdentities = new();

        SignUpService service = new(
            connectionFactory.Object,
            identityRepositoriesFactory.Object,
            clientRepositoriesFactory.Object,
            Mock.Of<IRegionRepositoriesFactory>(),
            ecommerceRepositoriesFactory.Object,
            agreementService.Object,
            staleIdentities.Object);

        return new SignUpContext(service, client, regionNetId, identityRepository, staleIdentities);
    }

    private sealed record ServiceContext(
        StaleClientIdentityService Service,
        Mock<IDbConnectionFactory> ConnectionFactory,
        Mock<IClientRepository> ClientRepository,
        Mock<IWorkplaceRepository> WorkplaceRepository,
        Mock<IIdentityRepository> IdentityRepository,
        Mock<IUserTokenRepository> UserTokenRepository);

    private sealed record SignUpContext(
        SignUpService Service,
        Client Client,
        Guid RegionNetId,
        Mock<IIdentityRepository> IdentityRepository,
        Mock<IStaleClientIdentityService> StaleIdentities);
}
