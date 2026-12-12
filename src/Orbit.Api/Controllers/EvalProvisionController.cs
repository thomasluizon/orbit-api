using Asp.Versioning;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orbit.Api.Authorization;
using Orbit.Api.Extensions;
using Orbit.Api.RateLimiting;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Queries;

namespace Orbit.Api.Controllers;

[Authorize(Policy = EvalAccountRequirement.PolicyName, AuthenticationSchemes = "JwtBearer")]
[ApiController]
[Tags("StagingEval")]
[ApiVersion(1.0)]
[ApiVersion(2.0)]
[Route("api/eval/accounts")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EvalProvisionController(ISender sender, IHostEnvironment environment) : ControllerBase
{
    public sealed record ProvisionEvalAccountRequest(string Email);

    [HttpPost]
    [DistributedRateLimit("ai-operations")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Provision(
        [FromBody] ProvisionEvalAccountRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsStaging())
            return NotFound();

        var result = await sender.Send(new ProvisionEvalAccountCommand(request.Email), cancellationToken);
        return result.ToPayGateAwareResult(value => Ok(value));
    }
}
