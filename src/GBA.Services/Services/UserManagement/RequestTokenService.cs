using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GBA.Common.Configuration;
using GBA.Common.Helpers;
using GBA.Common.IdentityConfiguration;
using GBA.Common.IdentityConfiguration.Entities;
using GBA.Common.ResourceNames;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Clients;
using GBA.Domain.EntityHelpers;
using GBA.Domain.IdentityEntities;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Identities.Contracts;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.Extensions.Localization;
using Microsoft.IdentityModel.Tokens;

namespace GBA.Services.Services.UserManagement;

public sealed class RequestTokenService : IRequestTokenService {
    public const string SessionIdClaimType = "gba:session_id";

    private static readonly JsonSerializerOptions _jsonSerializerOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    private readonly IClientRepositoriesFactory _clientRepositoriesFactory;

    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IIdentityRepositoriesFactory _identityRepositoriesFactory;

    private readonly IStringLocalizer<SharedResource> _localizer;

    private readonly IStaleClientIdentityService _staleClientIdentityService;

    public RequestTokenService(
        IIdentityRepositoriesFactory identityRepositoriesFactory,
        IClientRepositoriesFactory clientRepositoriesFactory,
        IDbConnectionFactory connectionFactory,
        IStringLocalizer<SharedResource> localizer,
        IStaleClientIdentityService staleClientIdentityService) {
        _identityRepositoriesFactory = identityRepositoriesFactory;
        _staleClientIdentityService = staleClientIdentityService;

        _clientRepositoriesFactory = clientRepositoriesFactory;

        _connectionFactory = connectionFactory;
        _localizer = localizer;
    }

    public async Task<Tuple<bool, string, CompleteAccessToken>> RefreshToken(string refreshToken) {
        try {
            if (string.IsNullOrEmpty(refreshToken))
                return new Tuple<bool, string, CompleteAccessToken>(false, "Refresh token invalid", null);

            using IDbConnection connection = _connectionFactory.NewIdentitySqlConnection();
            string decryptedToken = DecryptRefreshToken(refreshToken);

            RefreshToken deserializedRefreshToken = JsonSerializer.Deserialize<RefreshToken>(decryptedToken, _jsonSerializerOptions);
            if (deserializedRefreshToken == null || string.IsNullOrEmpty(deserializedRefreshToken.UserId))
                throw new Exception("Refresh token invalid");

            if (deserializedRefreshToken.ExpireAt < DateTime.UtcNow) throw new Exception("Refresh token expired");

            IUserTokenRepository userTokenRepository = _identityRepositoriesFactory.NewUserTokenRepository(connection);
            UserToken currentToken = userTokenRepository.GetByUserId(deserializedRefreshToken.UserId);
            if (currentToken == null || !IsRefreshTokenMatch(currentToken.Token, refreshToken))
                throw new Exception("Refresh token invalid");

            Tuple<ClaimsIdentity, UserIdentity> result = await _identityRepositoriesFactory.NewIdentityRepository()
                .AuthAndGetClaimsIdentityByUserId(deserializedRefreshToken.UserId);

            if (result == null) throw new Exception("Refresh token invalid");
            if (!IsAllowedUserType(result.Item2.UserType)) throw new Exception("Refresh token invalid");
            if (_staleClientIdentityService.IsStale(result.Item2))
                return new Tuple<bool, string, CompleteAccessToken>(false, _localizer[SharedResourceNames.CLIENT_ACCOUNT_NOT_FOUND], null);

            CompleteAccessToken rotatedToken = GenerateAccessAndRefreshToken(
                userTokenRepository,
                result.Item1.Claims,
                result.Item2,
                currentToken,
                deserializedRefreshToken.SessionId);
            if (rotatedToken == null) throw new Exception("Refresh token invalid");

            return new Tuple<bool, string, CompleteAccessToken>(true, string.Empty, rotatedToken);
        } catch (Exception exception) when (!IsInfrastructureFailure(exception)) {
            return new Tuple<bool, string, CompleteAccessToken>(false, "Refresh token invalid", null);
        }
    }

    public async Task<Tuple<bool, string, CompleteAccessToken>> RequestToken(string userName, string password) {
        try {
            if (string.IsNullOrEmpty(userName) || string.IsNullOrEmpty(password)) return new Tuple<bool, string, CompleteAccessToken>(false, "Invalid credentials", null);

            Regex regionCodeRegex = new(@"^(\D{2,3}\d{5})$");

            Tuple<ClaimsIdentity, string, UserIdentity> identityResult;
            IIdentityRepository identityRepository =
                _identityRepositoriesFactory.NewIdentityRepository();

            using (IDbConnection connection = _connectionFactory.NewSqlConnection()) {
                // Console creates the Identity account with the supplied login. Prefer that
                // stable identity over non-unique client contact fields such as phone/email.
                UserIdentity exactLoginUser = await identityRepository.GetUserName(userName);
                if (exactLoginUser != null) {
                    identityResult =
                        await identityRepository.AuthAndGetClaimsIdentity(exactLoginUser, password);
                } else if (regionCodeRegex.IsMatch(userName)) {
                    Guid clientNetId = _clientRepositoriesFactory.NewClientRepository(connection).GetClientNetIdByRegionCode(userName);

                    if (clientNetId.Equals(Guid.Empty))
                        return new Tuple<bool, string, CompleteAccessToken>(false, "Invalid credentials", null);

                    identityResult =
                        await identityRepository.AuthAndGetClaimsIdentityByNetId(clientNetId.ToString(), password, userName);
                } else {
                    Client clientEmail = _clientRepositoriesFactory.NewClientRepository(connection).GetEmail(userName);
                    if (clientEmail == null) {
                        foreach (string mobileNumberCandidate in BuildMobileNumberCandidates(userName)) {
                            clientEmail = _clientRepositoriesFactory.NewClientRepository(connection).GetClientNetIdByMobileNumber(mobileNumberCandidate);
                            if (clientEmail != null) break;
                        }
                    }

                    if (clientEmail != null)
                        identityResult =
                            await identityRepository.AuthAndGetClaimsIdentityByNetId(clientEmail.NetUid.ToString(), password, userName);
                    else
                        identityResult = await identityRepository.AuthAndGetClaimsIdentity(userName, password);
                }

                if (identityResult.Item1 == null) return new Tuple<bool, string, CompleteAccessToken>(false, identityResult.Item2, null);
                if (!IsAllowedUserType(identityResult.Item3.UserType))
                    return new Tuple<bool, string, CompleteAccessToken>(false, _localizer[SharedResourceNames.INVALID_CREDENTIALS], null);
                if (_staleClientIdentityService.IsStale(identityResult.Item3))
                    return new Tuple<bool, string, CompleteAccessToken>(false, _localizer[SharedResourceNames.CLIENT_ACCOUNT_NOT_FOUND], null);

                Client client = _clientRepositoriesFactory.NewClientRepository(connection).GetByNetIdWithRoleAndType(identityResult.Item3.NetId);

                if (client?.ClientInRole != null) {
                    if (CultureInfo.CurrentCulture.TwoLetterISOLanguageName.Equals("uk")) {
                        if (!client.ClientInRole.ClientTypeRoleId.Equals(1)) return new Tuple<bool, string, CompleteAccessToken>(false, "Invalid region", null);
                    } else {
                        if (client.ClientInRole.ClientTypeRoleId.Equals(1)) return new Tuple<bool, string, CompleteAccessToken>(false, "Invalid region", null);
                    }
                }
            }

            using (IDbConnection identityConnection = _connectionFactory.NewIdentitySqlConnection()) {
                return new Tuple<bool, string, CompleteAccessToken>(
                    true,
                    string.Empty,
                    GenerateAccessAndRefreshToken(
                        _identityRepositoriesFactory.NewUserTokenRepository(identityConnection),
                        identityResult.Item1.Claims,
                        identityResult.Item3
                    )
                );
            }
        } catch (Exception exception) when (!IsInfrastructureFailure(exception)) {
            return new Tuple<bool, string, CompleteAccessToken>(false, _localizer[SharedResourceNames.INVALID_CREDENTIALS], null);
        }
    }

    private static bool IsInfrastructureFailure(Exception exception) {
        for (Exception current = exception; current != null; current = current.InnerException)
            if (current is DbException or TimeoutException or IOException ||
                (current is InvalidOperationException && current.Source == "Microsoft.Data.SqlClient"))
                return true;

        return false;
    }

    private static IEnumerable<string> BuildMobileNumberCandidates(string userName) {
        List<string> candidates = new() { userName };

        string digits = Regex.Replace(userName, @"\D", "");
        if (digits.Length >= 9) {
            candidates.Add(digits);

            string localNumber = digits.Length > 10 && digits.StartsWith("38")
                ? digits.Substring(2)
                : digits;
            if (localNumber.Length == 9)
                localNumber = "0" + localNumber;

            candidates.Add(localNumber);
            if (localNumber.StartsWith("0"))
                candidates.Add("38" + localNumber);
        }

        return candidates.Distinct();
    }

    private CompleteAccessToken GenerateAccessAndRefreshToken(
        IUserTokenRepository userTokensRepository,
        IEnumerable<Claim> claims,
        UserIdentity user,
        UserToken expectedCurrentToken = null,
        string sessionId = null) {
        DateTime now = DateTime.UtcNow;
        string boundSessionId = Guid.TryParseExact(sessionId, "N", out _)
            ? sessionId.ToLowerInvariant()
            : Guid.NewGuid().ToString("N");
        IEnumerable<Claim> accessClaims = claims
            .Where(claim => !string.Equals(
                claim.Type,
                SessionIdClaimType,
                StringComparison.Ordinal))
            .Append(new Claim(SessionIdClaimType, boundSessionId));

        JwtSecurityToken jwt = new(
            AuthOptions.ISSUER,
            AuthOptions.AUDIENCE,
            notBefore: now,
            claims: accessClaims,
            expires: now.Add(TimeSpan.FromMinutes(AuthOptions.LIFETIME)),
            signingCredentials: new SigningCredentials(AuthOptions.GetSymmetricSecurityKey(), SecurityAlgorithms.HmacSha256)
        );

        RefreshToken newRefreshToken = new() {
            UserId = user.Id,
            SessionId = boundSessionId,
            ExpireAt = DateTime.UtcNow.AddMinutes(AuthOptions.REFRESH_LIFETIME)
        };

        string encryptedRefreshToken = AesManager.Encrypt(JsonSerializer.Serialize(newRefreshToken));
        string hashedRefreshToken = HashRefreshToken(encryptedRefreshToken);

        if (expectedCurrentToken != null) {
            if (!userTokensRepository.TryReplace(
                    expectedCurrentToken.Id,
                    expectedCurrentToken.UserId,
                    expectedCurrentToken.Token,
                    hashedRefreshToken))
                return null;
        } else if (userTokensRepository.IsTokenExistForUser(user.Id)) {
            UserToken userToken = userTokensRepository.GetByUserId(user.Id);

            userToken.Token = hashedRefreshToken;

            userTokensRepository.Update(userToken);
        } else {
            UserToken userToken = new() {
                Token = hashedRefreshToken,
                UserId = user.Id
            };

            userTokensRepository.Add(userToken);
        }

        return new CompleteAccessToken {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(jwt),
            RefreshToken = encryptedRefreshToken,
            UserNetUid = user.NetId
        };
    }

    public Task<bool> RevokeRefreshToken(string refreshToken) {
        if (string.IsNullOrEmpty(refreshToken)) return Task.FromResult(true);

        RefreshToken deserializedRefreshToken;
        try {
            deserializedRefreshToken =
                JsonSerializer.Deserialize<RefreshToken>(DecryptRefreshToken(refreshToken), _jsonSerializerOptions);
        } catch (FormatException) {
            return Task.FromResult(true);
        } catch (CryptographicException) {
            return Task.FromResult(true);
        } catch (JsonException) {
            return Task.FromResult(true);
        }

        if (deserializedRefreshToken == null || string.IsNullOrEmpty(deserializedRefreshToken.UserId))
            return Task.FromResult(true);

        // Malformed or already-absent credentials are an idempotent no-op. A valid current token
        // is revoked with compare-and-swap; connection and repository failures must escape so
        // callers never report logout success while the durable token remains active.
        using IDbConnection connection = _connectionFactory.NewIdentitySqlConnection();
        IUserTokenRepository userTokenRepository = _identityRepositoriesFactory.NewUserTokenRepository(connection);
        UserToken currentToken = userTokenRepository.GetByUserId(deserializedRefreshToken.UserId);
        if (currentToken == null || string.IsNullOrEmpty(currentToken.Token))
            return Task.FromResult(true);
        if (!IsRefreshTokenMatch(currentToken.Token, refreshToken))
            return Task.FromResult(false);

        string expectedToken = currentToken.Token;
        if (userTokenRepository.TryReplace(
                currentToken.Id,
                currentToken.UserId,
                expectedToken,
                string.Empty))
            return Task.FromResult(true);

        UserToken concurrentToken = userTokenRepository.GetByUserId(deserializedRefreshToken.UserId);
        return Task.FromResult(concurrentToken == null || string.IsNullOrEmpty(concurrentToken.Token));
    }

    internal static string DecryptRefreshToken(string refreshToken) {
        try {
            return AesManager.Decrypt(refreshToken);
        } catch (Exception) when (SecuritySettings.Instance.AcceptLegacySharedTokens &&
                                  SecuritySettings.Instance.LegacyRefreshKeyMaterial.Length > 0) {
            return AesManager.DecryptWithKeyMaterial(refreshToken, SecuritySettings.Instance.LegacyRefreshKeyMaterial);
        }
    }

    private static bool IsAllowedUserType(IdentityUserType userType) {
        if (userType == IdentityUserType.Client || userType == IdentityUserType.Workplace) return true;

        return userType == IdentityUserType.User
               && string.Equals(
                   Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
                   "Development",
                   StringComparison.OrdinalIgnoreCase
               );
    }

    private static bool IsRefreshTokenMatch(string storedToken, string presentedToken) {
        if (string.IsNullOrEmpty(storedToken) || string.IsNullOrEmpty(presentedToken))
            return false;

        return SecureEquals(storedToken, HashRefreshToken(presentedToken));
    }

    private static string HashRefreshToken(string token) {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        byte[] hashBytes = SHA256.HashData(tokenBytes);
        return Convert.ToHexString(hashBytes);
    }

    private static bool SecureEquals(string left, string right) {
        byte[] leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        byte[] rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }
}
