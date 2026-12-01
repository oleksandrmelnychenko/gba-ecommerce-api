using System;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GBA.Common.IdentityConfiguration.Entities;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Common.WebApi;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Domain.Entities.Clients;
using GBA.Domain.EntityHelpers;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Clients;
using GBA.Services.Services.UserManagement.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace GBA.Ecommerce.Controllers.UserManagement;

[AssignControllerRoute(WebApiEnvironmnet.Current, WebApiVersion.ApiVersion1, ApplicationSegments.UserManagement)]
public sealed class UserManagementController(
    IResponseFactory responseFactory,
    ISignUpService signUpService,
    IRequestTokenService requestTokenService,
    IEmailAvailabilityService emailAvailabilityService,
    IEmailValidationService emailValidationService,
    IClientRegistrationTaskService clientRegistrationTaskService)
    : WebApiControllerBase(responseFactory) {
    private static readonly Regex _phoneNumberPattern = new(@"^\d{9,15}$", RegexOptions.Compiled);

    [HttpPost]
    [AllowAnonymous]
    [AssignActionRoute(UserManagementSegments.SIGN_UP)]
    [EnableRateLimiting("sign-up")]
    [Consumes("application/json")]
    [RequestSizeLimit(131072)]
    public async Task<IActionResult> SignUp([FromBody] SignUpRequest request) {
        if (request?.Client == null) {
            return BadRequest(ErrorResponseBody("Client payload is required", HttpStatusCode.BadRequest));
        }

        if (string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(ErrorResponseBody("Password is required", HttpStatusCode.BadRequest));
        if (request.EcommerceRegionNetId == Guid.Empty)
            return BadRequest(ErrorResponseBody("Ecommerce region is required", HttpStatusCode.BadRequest));

        Client client = BuildSignUpClient(request.Client);
        Tuple<IdentityResponse, Client> identityResponse;
        try {
            identityResponse = await signUpService.SignUp(
                client,
                request.Password,
                request.EcommerceRegionNetId
            );
        } catch (DefaultAgreementTemplateUnavailableException) {
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                ErrorResponseBody("Registration is temporarily unavailable.", HttpStatusCode.ServiceUnavailable));
        }

        if (identityResponse.Item1.Succeeded) {
            await clientRegistrationTaskService.Add(identityResponse.Item2);

            Tuple<bool, string, CompleteAccessToken> result =
                await requestTokenService.RequestToken(client.MobileNumber, request.Password);

            if (!result.Item1 || result.Item3 == null)
                return StatusCode(
                    (int)HttpStatusCode.InternalServerError,
                    ErrorResponseBody("Account was created, but the session could not be started. Sign in again.", HttpStatusCode.InternalServerError));

            return Ok(SuccessResponseBody(result.Item3));
        }

        return BadRequest(ErrorResponseBody(identityResponse.Item1.Errors.FirstOrDefault()?.Description, HttpStatusCode.BadRequest));
    }

    [HttpPost]
    [AllowAnonymous]
    [AssignActionRoute(UserManagementSegments.GET_TOKEN)]
    [EnableRateLimiting("login")]
    [Consumes("application/json")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> GetTokenPostAsync([FromBody] LoginRequest request) {
        if (string.IsNullOrEmpty(request?.Username) || string.IsNullOrEmpty(request?.Password))
            return BadRequest(ErrorResponseBody("Username and password are required", HttpStatusCode.BadRequest));

        return await RequestTokenAsync(request.Username, request.Password);
    }

    public sealed class LoginRequest {
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }

    public sealed class SignUpRequest {
        public SignUpClientRequest? Client { get; set; }
        public string Password { get; set; } = string.Empty;
        public Guid EcommerceRegionNetId { get; set; }
    }

    public sealed class SignUpClientRequest {
        public bool IsIndividual { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string MiddleName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public string MobileNumber { get; set; } = string.Empty;
    }

    [HttpPost]
    [AllowAnonymous]
    [AssignActionRoute(UserManagementSegments.REFRESH_TOKEN)]
    [EnableRateLimiting("token-refresh")]
    [Consumes("application/json")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> RefreshTokenAsync([FromBody] RefreshTokenRequest request) {
        if (string.IsNullOrEmpty(request?.Token))
            return BadRequest(ErrorResponseBody("Refresh token is required", HttpStatusCode.BadRequest));

        return await RefreshTokenCoreAsync(request.Token);
    }

    public sealed class RefreshTokenRequest {
        public string Token { get; set; } = string.Empty;
    }

    [HttpPost]
    [AllowAnonymous]
    [AssignActionRoute(UserManagementSegments.LOGOUT)]
    [EnableRateLimiting("logout")]
    [Consumes("application/json")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> LogoutAsync([FromBody] RefreshTokenRequest request) {
        try {
            if (!string.IsNullOrEmpty(request?.Token) &&
                !await requestTokenService.RevokeRefreshToken(request.Token))
                return Conflict(ErrorResponseBody(
                    "The session changed while logout was in progress. Please retry.",
                    HttpStatusCode.Conflict));
        } catch (Exception exc) {
            Logger.Error(exc, "Shop logout refresh-token revocation failed.");
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                ErrorResponseBody(
                    "Logout could not be completed. Please retry.",
                    HttpStatusCode.ServiceUnavailable));
        }

        return Ok(SuccessResponseBody(null));
    }

    [HttpGet]
    [AllowAnonymous]
    [AssignActionRoute(UserManagementSegments.IS_EMAIL_AVAILABLE)]
    [EnableRateLimiting("email-check")]
    public async Task<IActionResult> CheckIsEmailAvaliable([FromQuery] string email) {
        bool isEmailValid = emailValidationService.IsEmailValid(email);

        if (!isEmailValid) return BadRequest(ErrorResponseBody("Email is not valid", HttpStatusCode.BadRequest));

        return Ok(SuccessResponseBody(await emailAvailabilityService.IsEmailAvailableAsync(email)));
    }

    private Client BuildSignUpClient(SignUpClientRequest request) {
        string name = request.Name?.Trim() ?? string.Empty;
        string fullName = request.FullName?.Trim() ?? string.Empty;
        string firstName = request.FirstName?.Trim() ?? string.Empty;
        string middleName = request.MiddleName?.Trim() ?? string.Empty;
        string lastName = request.LastName?.Trim() ?? string.Empty;
        string email = request.EmailAddress?.Trim() ?? string.Empty;
        string mobileNumber = request.MobileNumber?.Trim() ?? string.Empty;

        if (name.Length is < 1 or > 200 ||
            fullName.Length > 250 ||
            firstName.Length > 100 ||
            middleName.Length > 100 ||
            lastName.Length > 100)
            throw new ArgumentException("Client name is invalid.");
        if (email.Length > 254 || !emailValidationService.IsEmailValid(email))
            throw new ArgumentException("Email is invalid.");
        if (!_phoneNumberPattern.IsMatch(mobileNumber))
            throw new ArgumentException("Mobile number is invalid.");

        return new Client {
            IsIndividual = request.IsIndividual,
            IsTemporaryClient = true,
            IsActive = false,
            IsBlocked = false,
            IsSubClient = false,
            IsTradePoint = false,
            IsForRetail = false,
            Name = name,
            FullName = fullName,
            FirstName = firstName,
            MiddleName = middleName,
            LastName = lastName,
            EmailAddress = email,
            MobileNumber = mobileNumber
        };
    }

    private async Task<IActionResult> RequestTokenAsync(string username, string password) {
        Tuple<bool, string, CompleteAccessToken> result;

        try {
            result = await requestTokenService.RequestToken(username, password);
        } catch (Exception exc) {
            Logger.Error(exc, "Shop login could not reach the identity store.");
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                ErrorResponseBody(
                    "Sign-in is temporarily unavailable. Please retry.",
                    HttpStatusCode.ServiceUnavailable));
        }

        if (!result.Item1) return BadRequest(ErrorResponseBody(result.Item2, HttpStatusCode.BadRequest));

        return Ok(SuccessResponseBody(result.Item3));
    }

    private async Task<IActionResult> RefreshTokenCoreAsync(string token) {
        Tuple<bool, string, CompleteAccessToken> result;

        try {
            result = await requestTokenService.RefreshToken(token);
        } catch (Exception exc) {
            Logger.Error(exc, "Shop token refresh could not reach the identity store.");
            return StatusCode(
                (int)HttpStatusCode.ServiceUnavailable,
                ErrorResponseBody(
                    "The session could not be refreshed right now. Please retry.",
                    HttpStatusCode.ServiceUnavailable));
        }

        if (!result.Item1) return BadRequest(ErrorResponseBody(result.Item2, HttpStatusCode.BadRequest));

        return Ok(SuccessResponseBody(result.Item3));
    }
}
