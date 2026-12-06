using System;
using System.Data;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.EntityHelpers;
using GBA.Domain.IdentityEntities;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.AspNetCore.Identity;

namespace GBA.Services.Services.UserManagement;

public sealed class StaleClientIdentityService(
    IDbConnectionFactory connectionFactory,
    IClientRepositoriesFactory clientRepositoriesFactory,
    IIdentityRepositoriesFactory identityRepositoriesFactory)
    : IStaleClientIdentityService {
    public bool IsStale(UserIdentity user) {
        if (user == null || user.UserType != IdentityUserType.Client || user.NetId == Guid.Empty) return false;

        using IDbConnection connection = connectionFactory.NewSqlConnection();

        if (clientRepositoriesFactory.NewClientRepository(connection).GetByNetIdWithoutIncludes(user.NetId) != null)
            return false;

        return clientRepositoriesFactory.NewWorkplaceRepository(connection).GetByNetId(user.NetId) == null;
    }

    public async Task<bool> TryRemove(UserIdentity user) {
        if (!IsStale(user)) return false;

        using (IDbConnection identityConnection = connectionFactory.NewIdentitySqlConnection()) {
            identityRepositoriesFactory.NewUserTokenRepository(identityConnection).RemoveByUserId(user.Id);
        }

        IdentityResult result = await identityRepositoriesFactory.NewIdentityRepository().RemoveUser(user);

        return result?.Succeeded == true;
    }
}
