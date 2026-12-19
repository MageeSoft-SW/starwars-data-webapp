using Microsoft.AspNetCore.Mvc;
using StarWarsData.ApiService.Features.InternalAuth;

namespace StarWarsData.ApiService.Features.Chat;

[ApiController]
[Route("api/chat/submissions")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubmissionsController(IInternalCaller caller, SubmissionAudit audit) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Export(CancellationToken ct)
    {
        if (!caller.IsAuthenticated && caller.GuestProof is null)
            return Unauthorized();
        return Ok(await audit.ExportAsync(ct));
    }

    [HttpDelete]
    public async Task<IActionResult> Erase(CancellationToken ct)
    {
        if (!caller.IsAuthenticated && caller.GuestProof is null)
            return Unauthorized();
        await audit.DeleteAsync(ct);
        return NoContent();
    }
}
