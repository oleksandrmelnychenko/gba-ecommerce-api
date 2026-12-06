using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using GBA.Common.IdentityConfiguration.Roles;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Clients;
using GBA.Domain.EntityHelpers;
using GBA.Domain.IdentityEntities;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Ecommerce.Contracts;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Domain.Repositories.Regions.Contracts;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.UserManagement.Contracts;

namespace GBA.Services.Services.UserManagement;

public sealed class SignUpService : ISignUpService {
    private readonly IClientAgreementService _clientAgreementService;

    private readonly IClientRepositoriesFactory _clientRepositoriesFactory;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IEcommerceAdminPanelRepositoriesFactory _ecommerceRepositoriesFactory;

    private readonly IIdentityRepositoriesFactory _identityRepositoriesFactory;

    private readonly IRegionRepositoriesFactory _regionRepositoriesFactory;

    private readonly IStaleClientIdentityService _staleClientIdentityService;

    public SignUpService(
        IDbConnectionFactory connectionFactory,
        IIdentityRepositoriesFactory identityRepositoriesFactory,
        IClientRepositoriesFactory clientRepositoriesFactory,
        IRegionRepositoriesFactory regionRepositoriesFactory,
        IEcommerceAdminPanelRepositoriesFactory ecommerceRepositoriesFactory,
        IClientAgreementService clientAgreementService,
        IStaleClientIdentityService staleClientIdentityService
    ) {
        _connectionFactory = connectionFactory;

        _identityRepositoriesFactory = identityRepositoriesFactory;

        _clientRepositoriesFactory = clientRepositoriesFactory;

        _regionRepositoriesFactory = regionRepositoriesFactory;
        _ecommerceRepositoriesFactory = ecommerceRepositoriesFactory;
        _clientAgreementService = clientAgreementService;
        _staleClientIdentityService = staleClientIdentityService;
    }

    public async Task<Tuple<IdentityResponse, Client>> SignUp(
        Client client,
        string password,
        Guid ecommerceRegionNetId) {
        await _clientAgreementService.EnsureDefaultAgreementTemplateAvailable();

        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IIdentityRepository identityRepository = _identityRepositoriesFactory.NewIdentityRepository();
            IClientRepository clientRepository = _clientRepositoriesFactory.NewClientRepository(connection);
            IRegionCodeRepository regionCodeRepository = _regionRepositoriesFactory.NewRegionCodeRepository(connection);
            IRegionRepository regionRepository = _regionRepositoriesFactory.NewRegionRepository(connection);
            var ecommerceRegion = _ecommerceRepositoriesFactory
                .NewEcommerceRegionRepository(connection)
                .GetByNetId(ecommerceRegionNetId);
            if (ecommerceRegion == null)
                throw new ArgumentException("A valid ecommerce region is required.");

            await ReleaseStaleClientIdentities(identityRepository, client);

            //client.RegionCode.RegionId = regionRepository.GetLastRecord().Id;
            //client.RegionCodeId = regionCodeRepository.Add(client.RegionCode);

            //client.IsTemporaryClient = true;
            client.IsFromECommerce = true;
            client.OrderExpireDays = 3;
            client.ClearCartAfterDays = Client.DefaultClearCartAfterDays;

            client.Id = clientRepository.Add(client);

            if (CultureInfo.CurrentCulture.TwoLetterISOLanguageName.ToLower().Equals("uk"))
                client.ClientInRole = new ClientInRole {
                    ClientTypeId = 2,
                    ClientTypeRoleId = 1,
                    ClientId = client.Id
                };
            else
                client.ClientInRole = new ClientInRole {
                    ClientTypeId = 2,
                    ClientTypeRoleId = 2,
                    ClientId = client.Id
                };

            _clientRepositoriesFactory.NewClientInRoleRepository(connection).Add(client.ClientInRole);

            client = clientRepository.GetById(client.Id);

            //UpdateAbbreviation
            if (!string.IsNullOrEmpty(client.LastName) || !string.IsNullOrEmpty(client.FirstName)) {
                if (!string.IsNullOrEmpty(client.LastName)) client.Abbreviation += client.LastName.ToCharArray()[0];
                if (!string.IsNullOrEmpty(client.FirstName)) client.Abbreviation += client.FirstName.ToCharArray()[0];

                clientRepository.UpdateAbbreviation(client);
            }

            UserIdentity user = new() {
                Email = client.EmailAddress,
                UserName = !string.IsNullOrEmpty(client.MobileNumber)
                    ? client.MobileNumber
                    : client.EmailAddress,
                PhoneNumber = client.MobileNumber,
                NetId = client.NetUid,
                Region = CultureInfo.CurrentCulture.TwoLetterISOLanguageName,
                UserType = IdentityUserType.Client
            };

            IdentityResponse response = await identityRepository.CreateUser(user, password, false);

            if (response.Succeeded) {
                var roleAndClaimsResult =
                    await identityRepository.AddUserRoleAndClaims(user, IdentityRoles.ClientUa);
                if (!roleAndClaimsResult.Succeeded) {
                    await identityRepository.DeleteUser(user);
                    clientRepository.Remove(client.Id);

                    IdentityResponse setupFailure = new() { Succeeded = false };
                    foreach (var error in roleAndClaimsResult.Errors)
                        setupFailure.Errors.Add(new ErrorItem {
                            Code = error.Code,
                            Description = error.Description
                        });

                    return new Tuple<IdentityResponse, Client>(setupFailure, client);
                }

                await _clientAgreementService.AddDefaultAgreementForClient(client, ecommerceRegion.IsLocalPayment);
            } else {
                clientRepository.Remove(client.Id);
            }

            return new Tuple<IdentityResponse, Client>(response, client);
    }

    private async Task ReleaseStaleClientIdentities(IIdentityRepository identityRepository, Client client) {
        string userName = !string.IsNullOrEmpty(client.MobileNumber)
            ? client.MobileNumber
            : client.EmailAddress;

        List<UserIdentity> blockers = new();
        foreach (UserIdentity candidate in new[] {
                     await identityRepository.FindByUserName(userName),
                     await identityRepository.FindByEmail(client.EmailAddress)
                 })
            if (candidate != null && blockers.All(blocker => blocker.Id != candidate.Id))
                blockers.Add(candidate);

        if (blockers.Count == 0 || !blockers.All(_staleClientIdentityService.IsStale)) return;

        foreach (UserIdentity blocker in blockers)
            await _staleClientIdentityService.TryRemove(blocker);
    }
}
