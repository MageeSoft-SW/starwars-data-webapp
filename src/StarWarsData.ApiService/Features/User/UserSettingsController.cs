using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using StarWarsData.ApiService.Features.Chat;
using StarWarsData.ApiService.Features.InternalAuth;
using StarWarsData.Services;

namespace StarWarsData.ApiService.Controllers;

[ApiController]
[Route("api/user/settings")]
public class UserSettingsController(
    SubmissionAudit audit,
    IInternalCaller caller,
    UserSettingsService userSettingsService,
    ChatSessionService chatSessionService,
    ByokChatClient byokChatClient,
    KeycloakAdminService keycloakAdminService
) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult> GetSettings(CancellationToken ct)
    {
        var userId = caller.UserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var settings = await userSettingsService.GetAsync(userId, ct);
        return Ok(new { hasOpenAiKey = settings?.OpenAiKeySet == true, updatedAt = settings?.UpdatedAt });
    }

    [HttpPut("openai-key")]
    public async Task<ActionResult> SetOpenAiKey([FromBody] SetKeyRequest request, CancellationToken ct)
    {
        var userId = caller.UserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        if (string.IsNullOrWhiteSpace(request.ApiKey) || !request.ApiKey.StartsWith("sk-"))
            return BadRequest(new { error = "Invalid OpenAI API key format. Keys should start with 'sk-'." });

        await userSettingsService.SetOpenAiKeyAsync(userId, request.ApiKey, ct);
        byokChatClient.InvalidateClient(userId);

        return Ok(new { hasOpenAiKey = true });
    }

    [HttpDelete("openai-key")]
    public async Task<ActionResult> RemoveOpenAiKey(CancellationToken ct)
    {
        var userId = caller.UserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        await userSettingsService.RemoveOpenAiKeyAsync(userId, ct);
        byokChatClient.InvalidateClient(userId);

        return Ok(new { hasOpenAiKey = false });
    }

    /// <summary>
    /// GDPR right to erasure — deletes all user data (settings, BYOK key, chat sessions).
    /// </summary>
    [HttpDelete("all-data")]
    public async Task<ActionResult> DeleteAllUserData(CancellationToken ct)
    {
        var userId = caller.UserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        byokChatClient.InvalidateClient(userId);
        await userSettingsService.DeleteAllUserDataAsync(userId, ct);
        var sessionsDeleted = await chatSessionService.DeleteAllUserDataAsync(userId, ct);

        await audit.DeleteAsync(ct);

        // Delete the user from Keycloak (GDPR right to erasure — removes account, federated links, sessions)
        var keycloakDeleted = await keycloakAdminService.DeleteUserAsync(userId, ct);

        return Ok(
            new
            {
                deleted = true,
                sessionsDeleted,
                keycloakDeleted,
            }
        );
    }

    /// <summary>
    /// GDPR right of access — exports all user data as a JSON file.
    /// </summary>
    [HttpGet("export")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult> ExportUserData(CancellationToken ct)
    {
        var userId = caller.UserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        var settings = await userSettingsService.GetAsync(userId, ct);
        var sessions = await chatSessionService.GetAllSessionsAsync(userId, ct);

        var export = new
        {
            exportedAt = DateTime.UtcNow,
            submissions = await audit.ExportAsync(ct),
            userId,
            settings = settings is null
                ? null
                : new
                {
                    hasOpenAiKey = settings.OpenAiKeySet,
                    encryptedOpenAiKey = settings.EncryptedOpenAiKey,
                    createdAt = settings.CreatedAt,
                    updatedAt = settings.UpdatedAt,
                },
            chatSessions = sessions.Select(s => new
            {
                s.Id,
                s.Title,
                s.CreatedAt,
                s.UpdatedAt,
                messages = s.Messages.Select(m => new
                {
                    m.Role,
                    m.Content,
                    m.Timestamp,
                    m.ToolName,
                    m.VisualizationType,
                }),
            }),
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(export, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        return File(json, "application/json", $"swdata-export-{DateTime.UtcNow:yyyy-MM-dd}.json");
    }

    public record SetKeyRequest(string ApiKey);
}
