namespace HomeGroup.API.Models.Entities;

/// <summary>
/// Особистий токен для підключення CRM до Claude / ChatGPT (MCP-конектор).
/// Зберігається лише SHA-256 токена; сам токен показується один раз при створенні.
/// Запити з ним виконуються від імені UserId з поточними правами його ролей.
/// </summary>
public class McpToken
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public User User { get; set; } = null!;

    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
}
