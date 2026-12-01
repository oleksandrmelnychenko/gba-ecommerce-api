using System;
using System.Data;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Repositories.Agreements.Contracts;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Currencies.Contracts;
using GBA.Domain.Repositories.Organizations.Contracts;
using GBA.Domain.Repositories.Pricings.Contracts;
using GBA.Domain.Repositories.Storages.Contracts;
using GBA.Services.Services.Clients;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace GBA.Ecommerce.Api.Tests;

public sealed class ClientAgreementServiceTests {
    [Fact]
    public async Task Missing_retail_template_fails_preflight_before_client_graph_access() {
        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IStorageRepository> storageRepository = new();
        storageRepository
            .Setup(repository => repository.GetWithHighestPriority(null))
            .Returns((GBA.Domain.Entities.Storage)null!);
        Mock<IStorageRepositoryFactory> storageFactory = new();
        storageFactory
            .Setup(factory => factory.NewStorageRepository(connection.Object))
            .Returns(storageRepository.Object);

        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        ClientAgreementService service = new(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            Mock.Of<IOrganizationRepositoriesFactory>(),
            Mock.Of<ICurrencyRepositoriesFactory>(),
            Mock.Of<IPricingRepositoriesFactory>(),
            Mock.Of<IAgreementRepositoriesFactory>(),
            storageFactory.Object,
            Mock.Of<ILogger<ClientAgreementService>>());

        DefaultAgreementTemplateUnavailableException exception =
            await Assert.ThrowsAsync<DefaultAgreementTemplateUnavailableException>(
                service.EnsureDefaultAgreementTemplateAvailable);

        Assert.Equal(
            "Ecommerce retail storage and agreement template are not configured.",
            exception.Message);
        clientRepositoriesFactory.Verify(
            factory => factory.NewClientRepository(It.IsAny<IDbConnection>()),
            Times.Never);
        clientRepositoriesFactory.Verify(
            factory => factory.NewClientAgreementRepository(It.IsAny<IDbConnection>()),
            Times.Never);
    }

    [Fact]
    public async Task Sub_client_selects_the_root_clients_fenix_agreement() {
        Guid actorNetId = Guid.NewGuid();
        Guid rootClientNetId = Guid.NewGuid();
        Guid fenixAgreementNetId = Guid.NewGuid();
        Agreement fenixAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = false };
        Agreement otherAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = true };
        Client rootClient = new() { NetUid = rootClientNetId };
        rootClient.ClientAgreements.Add(new ClientAgreement {
            NetUid = fenixAgreementNetId,
            Agreement = fenixAgreement
        });
        rootClient.ClientAgreements.Add(new ClientAgreement {
            NetUid = Guid.NewGuid(),
            Agreement = otherAgreement
        });

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRootNetIdBySubClientNetId(actorNetId))
            .Returns(rootClientNetId);
        clientRepository
            .Setup(repository => repository.GetByNetId(rootClientNetId, true))
            .Returns(rootClient);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);

        Mock<IAgreementRepository> agreementRepository = new();
        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(agreementRepository.Object);

        ClientAgreementService service = CreateService(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            agreementRepositoriesFactory.Object);

        Client result = await service.UpdateSelectedClientAgreement(
            actorNetId,
            fenixAgreementNetId);

        Assert.Same(rootClient, result);
        Assert.True(fenixAgreement.IsSelected);
        Assert.False(otherAgreement.IsSelected);
        clientRepository.Verify(
            repository => repository.GetByNetId(actorNetId, true),
            Times.Never);
        agreementRepository.Verify(
            repository => repository.UpdateIsSelected(fenixAgreement.NetUid, true),
            Times.Once);
        agreementRepository.Verify(
            repository => repository.UpdateIsSelected(otherAgreement.NetUid, false),
            Times.Once);
        agreementRepository.Verify(
            repository => repository.Update(It.IsAny<Agreement>()),
            Times.Never);
    }

    [Fact]
    public async Task Direct_client_keeps_its_own_agreement_context() {
        Guid actorNetId = Guid.NewGuid();
        Guid agreementNetId = Guid.NewGuid();
        Agreement agreement = new() { NetUid = Guid.NewGuid(), IsSelected = false };
        Client directClient = new() { NetUid = actorNetId };
        directClient.ClientAgreements.Add(new ClientAgreement {
            NetUid = agreementNetId,
            Agreement = agreement
        });

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRootNetIdBySubClientNetId(actorNetId))
            .Returns(Guid.Empty);
        clientRepository
            .Setup(repository => repository.GetByNetId(actorNetId, true))
            .Returns(directClient);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);

        Mock<IAgreementRepository> agreementRepository = new();
        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(agreementRepository.Object);

        ClientAgreementService service = CreateService(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            agreementRepositoriesFactory.Object);

        Client result = await service.UpdateSelectedClientAgreement(
            actorNetId,
            agreementNetId);

        Assert.Same(directClient, result);
        Assert.True(agreement.IsSelected);
        clientRepository.Verify(
            repository => repository.GetByNetId(actorNetId, true),
            Times.Once);
        agreementRepository.Verify(
            repository => repository.UpdateIsSelected(agreement.NetUid, true),
            Times.Once);
        agreementRepository.Verify(
            repository => repository.Update(It.IsAny<Agreement>()),
            Times.Never);
    }

    [Fact]
    public async Task An_agreement_outside_the_callers_client_tree_is_rejected_and_nothing_is_unselected() {
        Guid actorNetId = Guid.NewGuid();
        Agreement selectedAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = true };
        Agreement otherAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = false };
        Client directClient = new() { NetUid = actorNetId };
        directClient.ClientAgreements.Add(new ClientAgreement { NetUid = Guid.NewGuid(), Agreement = selectedAgreement });
        directClient.ClientAgreements.Add(new ClientAgreement { NetUid = Guid.NewGuid(), Agreement = otherAgreement });

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRootNetIdBySubClientNetId(actorNetId))
            .Returns(Guid.Empty);
        clientRepository
            .Setup(repository => repository.GetByNetId(actorNetId, true))
            .Returns(directClient);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);

        Mock<IAgreementRepository> agreementRepository = new();
        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(agreementRepository.Object);

        ClientAgreementService service = CreateService(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            agreementRepositoriesFactory.Object);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateSelectedClientAgreement(actorNetId, Guid.NewGuid()));

        Assert.True(selectedAgreement.IsSelected);
        Assert.False(otherAgreement.IsSelected);
        agreementRepository.Verify(
            repository => repository.Update(It.IsAny<Agreement>()),
            Times.Never);
        agreementRepository.Verify(
            repository => repository.UpdateIsSelected(It.IsAny<Guid>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Fact]
    public async Task Selecting_the_agreement_that_is_already_selected_writes_nothing() {
        Guid actorNetId = Guid.NewGuid();
        Guid selectedClientAgreementNetId = Guid.NewGuid();
        Agreement selectedAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = true };
        Agreement otherAgreement = new() { NetUid = Guid.NewGuid(), IsSelected = false };
        Client directClient = new() { NetUid = actorNetId };
        directClient.ClientAgreements.Add(new ClientAgreement { NetUid = selectedClientAgreementNetId, Agreement = selectedAgreement });
        directClient.ClientAgreements.Add(new ClientAgreement { NetUid = Guid.NewGuid(), Agreement = otherAgreement });

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRootNetIdBySubClientNetId(actorNetId))
            .Returns(Guid.Empty);
        clientRepository
            .Setup(repository => repository.GetByNetId(actorNetId, true))
            .Returns(directClient);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);

        Mock<IAgreementRepository> agreementRepository = new();
        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(agreementRepository.Object);

        ClientAgreementService service = CreateService(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            agreementRepositoriesFactory.Object);

        Client result = await service.UpdateSelectedClientAgreement(actorNetId, selectedClientAgreementNetId);

        Assert.Same(directClient, result);
        Assert.True(selectedAgreement.IsSelected);
        agreementRepository.Verify(
            repository => repository.Update(It.IsAny<Agreement>()),
            Times.Never);
        agreementRepository.Verify(
            repository => repository.UpdateIsSelected(It.IsAny<Guid>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Fact]
    public async Task A_workplace_can_select_only_an_agreement_assigned_to_it() {
        Guid actorNetId = Guid.NewGuid();
        Guid assignedNetId = Guid.NewGuid();
        WorkplaceClientAgreement selected = new() {
            IsSelected = true,
            ClientAgreement = new ClientAgreement { NetUid = Guid.NewGuid() }
        };
        WorkplaceClientAgreement assigned = new() {
            IsSelected = false,
            ClientAgreement = new ClientAgreement { NetUid = assignedNetId }
        };
        GBA.Domain.Entities.Workplace workplace = new() { MainClient = new Client { NetUid = Guid.NewGuid() } };
        workplace.WorkplaceClientAgreements.Add(selected);
        workplace.WorkplaceClientAgreements.Add(assigned);

        Mock<IWorkplaceRepository> workplaceRepository = new();
        workplaceRepository
            .Setup(repository => repository.GetByNetIdWithClient(actorNetId))
            .Returns(workplace);
        ClientAgreementService service = CreateWorkplaceService(actorNetId, workplaceRepository);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateSelectedClientAgreement(actorNetId, Guid.NewGuid()));

        Assert.True(selected.IsSelected);
        workplaceRepository.Verify(
            repository => repository.UpdateWorkplaceClientAgreement(It.IsAny<WorkplaceClientAgreement>()),
            Times.Never);

        Client result = await service.UpdateSelectedClientAgreement(actorNetId, assignedNetId);

        Assert.Same(workplace.MainClient, result);
        Assert.Same(workplace, result.CurrentWorkplace);
        Assert.False(selected.IsSelected);
        Assert.True(assigned.IsSelected);
    }

    [Fact]
    public async Task A_caller_that_is_neither_a_client_nor_a_workplace_is_rejected_instead_of_crashing() {
        Guid actorNetId = Guid.NewGuid();
        Mock<IWorkplaceRepository> missingWorkplace = new();
        missingWorkplace
            .Setup(repository => repository.GetByNetIdWithClient(actorNetId))
            .Returns((GBA.Domain.Entities.Workplace)null!);
        Mock<IWorkplaceRepository> orphanWorkplace = new();
        orphanWorkplace
            .Setup(repository => repository.GetByNetIdWithClient(actorNetId))
            .Returns(new GBA.Domain.Entities.Workplace());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateWorkplaceService(actorNetId, missingWorkplace).UpdateSelectedClientAgreement(actorNetId, Guid.NewGuid()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateWorkplaceService(actorNetId, orphanWorkplace).UpdateSelectedClientAgreement(actorNetId, Guid.NewGuid()));
    }

    [Fact]
    public async Task A_web_sign_up_agreement_gets_its_ukrainian_name() {
        Client retailClient = new() { NetUid = Guid.NewGuid() };
        Agreement stored = null!;

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IStorageRepository> storageRepository = new();
        storageRepository
            .Setup(repository => repository.GetWithHighestPriority(null))
            .Returns(new GBA.Domain.Entities.Storage { OrganizationId = 7, ForVatProducts = false });
        Mock<IStorageRepositoryFactory> storageFactory = new();
        storageFactory
            .Setup(factory => factory.NewStorageRepository(connection.Object))
            .Returns(storageRepository.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRetailClient())
            .Returns(retailClient);
        Mock<IClientAgreementRepository> clientAgreementRepository = new();
        clientAgreementRepository
            .Setup(repository => repository.GetByClientNetIdWithOrWithoutVat(retailClient.NetUid, 7, false))
            .Returns(new ClientAgreement {
                Agreement = new Agreement {
                    Name = "Retail template",
                    Organization = new GBA.Domain.Entities.Organization { Id = 7, Code = "FX" }
                }
            });
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientAgreementRepository(connection.Object))
            .Returns(clientAgreementRepository.Object);

        Mock<IAgreementRepository> agreementRepository = new();
        agreementRepository
            .Setup(repository => repository.Add(It.IsAny<Agreement>()))
            .Callback<Agreement>(agreement => stored = agreement)
            .Returns(99);
        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(agreementRepository.Object);

        ClientAgreementService service = new(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            Mock.Of<IOrganizationRepositoriesFactory>(),
            Mock.Of<ICurrencyRepositoriesFactory>(),
            Mock.Of<IPricingRepositoriesFactory>(),
            agreementRepositoriesFactory.Object,
            storageFactory.Object,
            Mock.Of<ILogger<ClientAgreementService>>());

        await service.AddDefaultAgreementForClient(new Client { Id = 5 }, false);

        Assert.Equal("Договір Concord", stored.Name);
        Assert.Equal("FX00001", stored.Number);
    }

    private static ClientAgreementService CreateWorkplaceService(
        Guid actorNetId,
        Mock<IWorkplaceRepository> workplaceRepository) {
        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetRootNetIdBySubClientNetId(actorNetId))
            .Returns(Guid.Empty);
        clientRepository
            .Setup(repository => repository.GetByNetId(actorNetId, true))
            .Returns((Client)null!);
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);
        clientRepositoriesFactory
            .Setup(factory => factory.NewWorkplaceRepository(connection.Object))
            .Returns(workplaceRepository.Object);

        Mock<IAgreementRepositoriesFactory> agreementRepositoriesFactory = new();
        agreementRepositoriesFactory
            .Setup(factory => factory.NewAgreementRepository(connection.Object))
            .Returns(Mock.Of<IAgreementRepository>());

        return CreateService(
            connectionFactory.Object,
            clientRepositoriesFactory.Object,
            agreementRepositoriesFactory.Object);
    }

    private static ClientAgreementService CreateService(
        IDbConnectionFactory connectionFactory,
        IClientRepositoriesFactory clientRepositoriesFactory,
        IAgreementRepositoriesFactory agreementRepositoriesFactory) {
        return new ClientAgreementService(
            connectionFactory,
            clientRepositoriesFactory,
            Mock.Of<IOrganizationRepositoriesFactory>(),
            Mock.Of<ICurrencyRepositoriesFactory>(),
            Mock.Of<IPricingRepositoriesFactory>(),
            agreementRepositoriesFactory,
            Mock.Of<IStorageRepositoryFactory>(),
            Mock.Of<ILogger<ClientAgreementService>>());
    }
}
