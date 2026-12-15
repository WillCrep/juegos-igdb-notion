using System.Data;
using System.Security.Cryptography;
using System.Text;
using FinanceApp.Models;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Data.SqlClient;

namespace FinanceApp;

public static class AuthHelper
{
    private static readonly Lazy<JwtTokenService> JwtTokens = new(() => new JwtTokenService());

    public static string GetConnectionString()
    {
        var connStr = Environment.GetEnvironmentVariable("SQL_CONNECTION_STRING");

        if (string.IsNullOrWhiteSpace(connStr))
        {
            throw new InvalidOperationException("La variable 'SQL_CONNECTION_STRING' está vacía o no se encuentra.");
        }
        return connStr;
    }

    public static string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations: 100_000,
            hashAlgorithm: HashAlgorithmName.SHA256,
            outputLength: 32
        );
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        var parts = storedHash.Split(':');
        if (parts.Length != 2) return false;

        byte[] salt = Convert.FromBase64String(parts[0]);
        byte[] originalHash = Convert.FromBase64String(parts[1]);

        byte[] newHash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations: 100_000,
            hashAlgorithm: HashAlgorithmName.SHA256,
            outputLength: 32
        );

        return CryptographicOperations.FixedTimeEquals(originalHash, newHash);
    }

    public static async Task<SessionTokenPair> CreateSessionTokenAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        AuthenticatedUser user)
    {
        var refreshToken = CreateRefreshToken();
        var refreshTokenHash = HashRefreshToken(refreshToken);
        var refreshExpiresAt = DateTime.UtcNow.AddDays(60);
        var tokens = CreateTokenPair(user, refreshToken, refreshExpiresAt);

        const string sql = """
            INSERT INTO BnkUserTokens (UserId, Token, ExpiresAt, TokenFamilyId)
            VALUES (@UserId, @Token, @ExpiresAt, @TokenFamilyId);
            """;

        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = user.UserId;
        cmd.Parameters.Add("@Token", SqlDbType.NVarChar, 128).Value = refreshTokenHash;
        cmd.Parameters.Add("@ExpiresAt", SqlDbType.DateTime2).Value = refreshExpiresAt;
        cmd.Parameters.Add("@TokenFamilyId", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();

        await cmd.ExecuteNonQueryAsync();
        return tokens;
    }

    public static async Task<(AuthenticatedUser? User, string? Error)> ValidateTokenAsync(HttpRequestData req)
    {
        var token = GetRequestToken(req);
        if (string.IsNullOrWhiteSpace(token))
        {
            return (null, "No se proporcionó un token de sesión.");
        }

        if (JwtTokens.Value.TryValidateBnkAccessToken(token, out var jwtUser))
        {
            return (jwtUser, null);
        }

        if (JwtTokenService.LooksLikeJwt(token))
        {
            return (null, "El token de sesión es inválido o expiró.");
        }

        try
        {
            using var conn = new SqlConnection(GetConnectionString());
            await conn.OpenAsync();

            var sql = @"
                SELECT u.UserId, u.Email, u.FullName, hm.HouseholdId, h.Name AS HouseholdName, ISNULL(hm.Role, 'MEMBER') AS Role, 
                h.InviteCode
                FROM BnkUserTokens t
                INNER JOIN BnkUsers u ON t.UserId = u.UserId
                LEFT JOIN BnkHouseholdMembers hm ON u.UserId = hm.UserId
                LEFT JOIN BnkHouseholds h ON hm.HouseholdId = h.HouseholdId
                WHERE t.Token = @Token AND t.ExpiresAt > SYSUTCDATETIME() AND t.IsRevoked = 0";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Token", SqlDbType.NVarChar, 128).Value = token;

            using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var userId = reader.GetInt32(0);
                var email = reader.GetString(1);
                var fullName = reader.GetString(2);
                int? householdId = reader.IsDBNull(3) ? null : reader.GetInt32(3);
                string? householdName = reader.IsDBNull(4) ? null : reader.GetString(4);
                string role = reader.GetString(5);
                string? inviteCode = reader.IsDBNull(6) ? null : reader.GetString(6); 

                return (new AuthenticatedUser(userId, email, fullName, householdId, householdName, role, inviteCode), null);
            }

            return (null, "Token de sesión no encontrado en BD o expirado.");
        }
        catch (SqlException ex)
        {
            return (null, $"Error en Azure SQL: {ex.Message}");
        }
    }

    public static async Task<SessionTokenPair?> RefreshSessionAsync(string refreshToken)
    {
        if (refreshToken.Length != 64 || !refreshToken.All(Uri.IsHexDigit))
        {
            return null;
        }

        var oldTokenHash = HashRefreshToken(refreshToken);
        var newRefreshToken = CreateRefreshToken();
        var newTokenHash = HashRefreshToken(newRefreshToken);
        await using var conn = new SqlConnection(GetConnectionString());
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

        int? userId = null;
        DateTime? refreshExpiresAt = null;
        await using (var rotate = new SqlCommand("""
            UPDATE BnkUserTokens
            SET Token = @NewToken
            OUTPUT INSERTED.UserId, INSERTED.ExpiresAt
            WHERE (Token = @OldTokenHash OR Token = @LegacyToken)
              AND ExpiresAt > SYSUTCDATETIME() AND IsRevoked = 0;
            """, conn, tx))
        {
            rotate.Parameters.Add("@NewToken", SqlDbType.NVarChar, 128).Value = newTokenHash;
            rotate.Parameters.Add("@OldTokenHash", SqlDbType.NVarChar, 128).Value = oldTokenHash;
            rotate.Parameters.Add("@LegacyToken", SqlDbType.NVarChar, 128).Value = refreshToken;
            await using var reader = await rotate.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                userId = reader.GetInt32(0);
                refreshExpiresAt = reader.GetDateTime(1);
            }
        }

        if (userId is null || refreshExpiresAt is null)
        {
            await tx.RollbackAsync();
            return null;
        }

        AuthenticatedUser? user;
        await using (var query = new SqlCommand("""
            SELECT TOP (1) u.UserId, u.Email, u.FullName, hm.HouseholdId,
                   h.Name AS HouseholdName, ISNULL(hm.Role, 'MEMBER') AS Role, h.InviteCode
            FROM BnkUsers u
            LEFT JOIN BnkHouseholdMembers hm ON u.UserId = hm.UserId
            LEFT JOIN BnkHouseholds h ON hm.HouseholdId = h.HouseholdId
            WHERE u.UserId = @UserId
            ORDER BY hm.HouseholdId;
            """, conn, tx))
        {
            query.Parameters.Add("@UserId", SqlDbType.Int).Value = userId.Value;
            await using var reader = await query.ExecuteReaderAsync();
            user = await reader.ReadAsync()
                ? ReadAuthenticatedUser(reader)
                : null;
        }

        if (user is null)
        {
            await tx.RollbackAsync();
            return null;
        }

        var tokens = CreateTokenPair(user, newRefreshToken, refreshExpiresAt.Value);
        await tx.CommitAsync();
        return tokens;
    }

    public static async Task RevokeRefreshTokenAsync(string refreshToken)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return;
        }

        await using var conn = new SqlConnection(GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("""
            UPDATE BnkUserTokens
            SET IsRevoked = 1
            WHERE (Token = @TokenHash OR Token = @LegacyToken) AND IsRevoked = 0;
            """, conn);
        cmd.Parameters.Add("@TokenHash", SqlDbType.NVarChar, 128).Value = HashRefreshToken(refreshToken);
        cmd.Parameters.Add("@LegacyToken", SqlDbType.NVarChar, 128).Value = refreshToken;
        await cmd.ExecuteNonQueryAsync();
    }

    private static string? GetRequestToken(HttpRequestData request)
    {
        foreach (var header in request.Headers)
        {
            if (header.Key.Equals("x-access-token", StringComparison.OrdinalIgnoreCase))
            {
                return header.Value.FirstOrDefault()?.Trim('"', '\'', ' ', '\t', '\r', '\n');
            }
        }

        if (request.Headers.TryGetValues("Authorization", out var authorization))
        {
            var value = authorization.FirstOrDefault();
            if (value is not null
                && value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return value[7..].Trim();
            }
        }

        return null;
    }

    private static AuthenticatedUser ReadAuthenticatedUser(SqlDataReader reader) =>
        new(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));

    private static SessionTokenPair CreateTokenPair(
        AuthenticatedUser user,
        string refreshToken,
        DateTime refreshExpiresAt)
    {
        var sessionId = HashRefreshToken(refreshToken);
        var accessToken = JwtTokens.Value.CreateBnkAccessToken(user, sessionId);
        return new SessionTokenPair(
            accessToken.Token,
            refreshToken,
            accessToken.ExpiresAt,
            refreshExpiresAt);
    }

    private static string CreateRefreshToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string HashRefreshToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}

public sealed record SessionTokenPair(
    string AccessToken,
    string RefreshToken,
    DateTime AccessTokenExpiresAt,
    DateTime RefreshTokenExpiresAt);