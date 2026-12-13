using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Arkiver;

public static class Identity
{
    public static void AddEntra(this IServiceCollection services, Settings settings)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                var issuer = $"https://login.microsoftonline.com/{settings.TenantId}/v2.0";
                options.Authority = issuer;
                options.MapInboundClaims = false;
                options.IncludeErrorDetails = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateAudience = true, ValidAudience = settings.ApiId.ToString(),
                    ValidateIssuer = true, ValidIssuer = issuer,
                    ValidateIssuerSigningKey = true, RequireSignedTokens = true,
                    RequireExpirationTime = true, ValidateLifetime = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = TimeSpan.FromMinutes(1)
                };
            });
        services.AddAuthorization();
    }

    // Opaque partition for per-account recovery in shared Outlook runtimes. Not an access token.
    public static string OwnerKey(Guid actor, Settings s) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{s.TenantId:N}/{s.ApiId:N}/{actor:N}")));

    public static Guid Actor(ClaimsPrincipal user, Settings s)
    {
        if (user.Identity?.IsAuthenticated != true) throw new ArchiveProblem(401, "sign_in");
        if (!Guid.TryParse(user.FindFirstValue("tid"), out var tenant) || tenant != s.TenantId ||
            !Guid.TryParse(user.FindFirstValue("azp"), out var client) || client != s.ClientId ||
            !Guid.TryParse(user.FindFirstValue("oid"), out var actor) ||
            user.FindFirstValue("scp")?.Split(' ').Contains("Archive.Write") != true ||
            !s.Grants.Any(g => g.UserId == actor))
            throw new ArchiveProblem(403, "forbidden");
        return actor;
    }
}
