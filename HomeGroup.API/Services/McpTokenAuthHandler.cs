using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using HomeGroup.API.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeGroup.API.Services;

/// <summary>
/// Автентифікація особистими MCP-токенами (<c>Authorization: Bearer hg_...</c>).
/// Права беруться з поточних ролей користувача, тож зміна ролей діє одразу.
/// Такий вхід позначається claim <c>amr=mcp</c>: з ним не можна міняти паролі й керувати токенами
/// (див. <see cref="McpTokens.BlockSensitive"/>).
/// </summary>
public class McpTokenAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AppDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = McpTokens.FromHeader(Request.Headers.Authorization.ToString());
        if (token is null) return AuthenticateResult.NoResult();

        var hash = McpTokens.Hash(token);
        var row = await db.McpTokens
            .Include(t => t.User).ThenInclude(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (row is null) return AuthenticateResult.Fail("Unknown token");

        var now = DateTime.UtcNow;
        if (row.LastUsedAt is null || now - row.LastUsedAt > TimeSpan.FromMinutes(1))
        {
            row.LastUsedAt = now;
            await db.SaveChangesAsync();
        }

        var claims = JwtService.BuildClaims(row.User);
        claims.Add(new Claim(McpTokens.MethodClaim, "mcp"));
        var identity = new ClaimsIdentity(claims, McpTokens.Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), McpTokens.Scheme));
    }
}

public static class McpTokens
{
    public const string Scheme = "McpToken";
    public const string Prefix = "hg_";
    public const string MethodClaim = "amr";
    public const int MaxPerUser = 10;

    public static string New() =>
        Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static string? FromHeader(string header)
    {
        const string bearer = "Bearer ";
        if (!header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[bearer.Length..].Trim();
        return token.StartsWith(Prefix) && token.Length <= 100 ? token : null;
    }

    public static bool IsMcp(ClaimsPrincipal user) => user.HasClaim(MethodClaim, "mcp");

    /// <summary>A token given to an AI assistant must not change passwords or mint and revoke tokens.</summary>
    public static async Task BlockSensitive(HttpContext context, Func<Task> next)
    {
        var path = context.Request.Path.Value ?? "";
        if (IsMcp(context.User) &&
            (path.Contains("/set-password", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/api/v1/admins/me/mcp-tokens", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/api/v1/auth", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { message = "Ця дія недоступна через токен для ШІ" });
            return;
        }
        await next();
    }
}
