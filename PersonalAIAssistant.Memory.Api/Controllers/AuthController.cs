using Asp.Versioning;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace PersonalAIAssistant.Memory.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/[controller]")]
[Route("api/[controller]")]
[ApiVersion("1.0")]
public class AuthController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;

    public AuthController(IConfiguration configuration, IWebHostEnvironment environment)
    {
        _configuration = configuration;
        _environment = environment;
    }

    public record LoginRequest(string UserId, string? TenantId = "default", string? GeminiApiKey = null);
    public record LoginResponse(string Token, string UserId, string TenantId, DateTime ExpiresAtUtc);

    /// <summary>
    /// Simulates client AI application login. Generates a signed JWT session token with user claims
    /// and optional client-provided Gemini API key (BYOK).
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Login([FromBody] LoginRequest request)
    {
        // This endpoint only simulates a user session for local development. It must
        // never mint credentials in deployed environments or accept caller-selected roles.
        if (!_environment.IsDevelopment())
            return NotFound();

        if (string.IsNullOrWhiteSpace(request.UserId))
            return BadRequest("UserId is required.");

        var jwtSecret = _configuration["Jwt:SecretKey"] ?? throw new InvalidOperationException("JWT signing key 'Jwt:SecretKey' is not configured.");
        var jwtIssuer = _configuration["Jwt:Issuer"] ?? "PersonalAIAssistant.Memory";
        var jwtAudience = _configuration["Jwt:Audience"] ?? "PersonalAIAssistant.Memory.Api";
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var expires = DateTime.UtcNow.AddDays(7);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, request.UserId),
            new(JwtRegisteredClaimNames.Name, request.UserId),
            new("tenant_id", request.TenantId ?? "default"),
            new(ClaimTypes.Role, "User")
        };

        if (!string.IsNullOrWhiteSpace(request.GeminiApiKey))
        {
            claims.Add(new Claim("gemini_api_key", request.GeminiApiKey.Trim()));
        }

        var token = new JwtSecurityToken(
            issuer: jwtIssuer,
            audience: jwtAudience,
            claims: claims,
            expires: expires,
            signingCredentials: creds
        );

        var tokenString = new JwtSecurityTokenHandler().WriteToken(token);

        return Ok(new LoginResponse(tokenString, request.UserId, request.TenantId ?? "default", expires));
    }
}
