using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using FinanceApp.Models;
using Microsoft.IdentityModel.Tokens;

namespace FinanceApp;

public sealed class JwtTokenService
{
    private const string Issuer = "juegos-igdb-notion";
    private const string Audience = "juegos-igdb-notion-api";
    private const string ApplicationClaim = "application";
    private static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromDays(7);

    private readonly SigningCredentials signingCredentials;
    private readonly TokenValidationParameters validationParameters;

    public JwtTokenService()
    {
        var signingKey = Environment.GetEnvironmentVariable("JWT_SIGNING_KEY");
        if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
        {
            throw new InvalidOperationException(
                "JWT_SIGNING_KEY debe configurarse con al menos 32 bytes aleatorios.");
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
        signingCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        validationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    }

    public IssuedAccessToken CreateBnkAccessToken(AuthenticatedUser user, string sessionId) =>
        CreateAccessToken(
            "bnk",
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.UserId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(JwtRegisteredClaimNames.Name, user.FullName),
                new Claim("role", user.Role),
                new Claim("session_id", sessionId),
                .. OptionalClaim("household_id", user.HouseholdId?.ToString()),
                .. OptionalClaim("household_name", user.HouseholdName),
                .. OptionalClaim("invite_code", user.InviteCode)
            ]);

    public IssuedAccessToken CreateArcadiaAccessToken(AuthenticatedAccount user, string sessionId) =>
        CreateAccessToken(
            "arcadia",
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.UserId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(JwtRegisteredClaimNames.Name, user.DisplayName),
                new Claim("session_id", sessionId)
            ]);

    public bool TryValidateBnkAccessToken(string token, out AuthenticatedUser? user)
    {
        user = null;
        var principal = TryValidateAccessToken(token, "bnk");
        if (principal is null
            || !int.TryParse(principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId)
            || string.IsNullOrWhiteSpace(principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value)
            || string.IsNullOrWhiteSpace(principal.FindFirst(JwtRegisteredClaimNames.Name)?.Value)
            || string.IsNullOrWhiteSpace(principal.FindFirst("role")?.Value)
            || !IsSessionId(principal.FindFirst("session_id")?.Value))
        {
            return false;
        }

        int? householdId = null;
        var householdIdValue = principal.FindFirst("household_id")?.Value;
        if (householdIdValue is not null)
        {
            if (!int.TryParse(householdIdValue, out var parsedHouseholdId))
            {
                return false;
            }

            householdId = parsedHouseholdId;
        }

        user = new AuthenticatedUser(
            userId,
            principal.FindFirst(JwtRegisteredClaimNames.Email)!.Value,
            principal.FindFirst(JwtRegisteredClaimNames.Name)!.Value,
            householdId,
            principal.FindFirst("household_name")?.Value,
            principal.FindFirst("role")!.Value,
            principal.FindFirst("invite_code")?.Value,
            principal.FindFirst("session_id")?.Value);
        return true;
    }

    public bool TryValidateArcadiaAccessToken(string token, out AuthenticatedAccount? user)
    {
        user = null;
        var principal = TryValidateAccessToken(token, "arcadia");
        if (principal is null
            || !Guid.TryParse(principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId)
            || string.IsNullOrWhiteSpace(principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value)
            || string.IsNullOrWhiteSpace(principal.FindFirst(JwtRegisteredClaimNames.Name)?.Value)
            || !IsSessionId(principal.FindFirst("session_id")?.Value))
        {
            return false;
        }

        user = new AuthenticatedAccount(
            userId,
            principal.FindFirst(JwtRegisteredClaimNames.Email)!.Value,
            principal.FindFirst(JwtRegisteredClaimNames.Name)!.Value,
            principal.FindFirst("session_id")?.Value);
        return true;
    }

    public static bool LooksLikeJwt(string token) =>
        token.Length <= 8192 && token.Count(character => character == '.') == 2;

    private static bool IsSessionId(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private IssuedAccessToken CreateAccessToken(string application, IEnumerable<Claim> claims)
    {
        var now = DateTime.UtcNow;
        var expiresAt = now.Add(AccessTokenLifetime);
        var tokenClaims = claims
            .Append(new Claim(ApplicationClaim, application))
            .Append(new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()));
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            tokenClaims,
            now,
            expiresAt,
            signingCredentials);
        return new IssuedAccessToken(CreateHandler().WriteToken(token), expiresAt);
    }

    private ClaimsPrincipal? TryValidateAccessToken(string token, string expectedApplication)
    {
        if (!LooksLikeJwt(token))
        {
            return null;
        }

        try
        {
            var principal = CreateHandler().ValidateToken(token, validationParameters, out _);
            return principal.FindFirst(ApplicationClaim)?.Value == expectedApplication
                ? principal
                : null;
        }
        catch (Exception exception) when (
            exception is SecurityTokenException
                or ArgumentException
                or FormatException
                or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static JwtSecurityTokenHandler CreateHandler() => new()
    {
        MapInboundClaims = false
    };

    private static IEnumerable<Claim> OptionalClaim(string name, string? value) =>
        value is null ? [] : [new Claim(name, value)];
}

public sealed record IssuedAccessToken(string Token, DateTime ExpiresAt);
