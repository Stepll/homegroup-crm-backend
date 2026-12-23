using System.Security.Claims;
using HomeGroup.API.Data;
using HomeGroup.API.Models.Entities;
using HomeGroup.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeGroup.API.Controllers;

/// <summary>
/// Особисті токени для підключення CRM до Claude чи ChatGPT. Кожен керує лише своїми токенами,
/// окремого права не потрібно: асистент отримує рівно ті права, що й сам користувач.
/// Посилання для конектора = Mcp:PublicUrl + "/" + токен.
/// </summary>
[ApiController]
[Route("api/v1/admins/me/mcp-tokens")]
[Authorize]
public class McpTokensController(AppDbContext db, IConfiguration config) : ControllerBase
{
    public record McpTokenDto(long Id, string Name, DateTime CreatedAt, DateTime? LastUsedAt);
    public record McpTokensResponse(string McpUrl, List<McpTokenDto> Tokens);
    public record CreateMcpTokenRequest(string? Name);
    public record CreatedMcpTokenResponse(long Id, string Name, DateTime CreatedAt, string Token, string ConnectorUrl);

    private string McpUrl => (config["Mcp:PublicUrl"] ?? "https://homegroup-crm.duckdns.org/mcp").TrimEnd('/');

    private long? CurrentUserId() =>
        long.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpGet]
    public async Task<ActionResult<McpTokensResponse>> List()
    {
        if (CurrentUserId() is not { } userId) return Unauthorized();
        var tokens = await db.McpTokens
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new McpTokenDto(t.Id, t.Name, t.CreatedAt, t.LastUsedAt))
            .ToListAsync();
        return Ok(new McpTokensResponse(McpUrl, tokens));
    }

    [HttpPost]
    public async Task<ActionResult<CreatedMcpTokenResponse>> Create(CreateMcpTokenRequest request)
    {
        if (CurrentUserId() is not { } userId) return Unauthorized();
        var name = string.IsNullOrWhiteSpace(request.Name) ? "Claude" : request.Name.Trim();
        if (name.Length > 60) return BadRequest(new { message = "Назва задовга (до 60 символів)" });
        if (await db.McpTokens.CountAsync(t => t.UserId == userId) >= McpTokens.MaxPerUser)
            return BadRequest(new { message = $"Не більше {McpTokens.MaxPerUser} токенів. Відкличте непотрібний." });

        var token = McpTokens.New();
        var row = new McpToken { UserId = userId, Name = name, TokenHash = McpTokens.Hash(token) };
        db.McpTokens.Add(row);
        await db.SaveChangesAsync();
        return Ok(new CreatedMcpTokenResponse(row.Id, row.Name, row.CreatedAt, token, $"{McpUrl}/{token}"));
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Revoke(long id)
    {
        if (CurrentUserId() is not { } userId) return Unauthorized();
        var row = await db.McpTokens.FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId);
        if (row is null) return NotFound(new { message = "Токен не знайдено" });
        db.McpTokens.Remove(row);
        await db.SaveChangesAsync();
        return NoContent();
    }
}
