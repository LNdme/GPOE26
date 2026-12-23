using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using User.Helper;
using User.Service;

namespace User.Endpoints;

public static class AccountRecoveryEndpoints
{
    public static void MapAccountRecoveryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth").WithTags("Auth");

        group.MapPost("/forgot-password", async (ForgotPasswordRequest req, AccountRecoveryService recovery, CancellationToken ct) =>
        {
            await recovery.RequestPasswordResetAsync(req.Email, ct);
            return Results.Accepted(value: new
            {
                message = "Si un compte correspond à cette adresse e-mail, un lien de réinitialisation vient d'être envoyé."
            });
        })
        .WithSummary("Demander une réinitialisation de mot de passe (sans énumération de comptes)")
        .Produces(202);

        group.MapPost("/reset-password", async (ResetPasswordRequest req, AccountRecoveryService recovery, CancellationToken ct) =>
        {
            var error = await recovery.ResetPasswordAsync(req.Token, req.NewPassword, ct);
            return error == AccountTokenError.None
                ? Results.Ok(new { message = "Votre mot de passe a été mis à jour. Vous pouvez vous connecter." })
                : Results.BadRequest(new { message = AccountRecoveryService.Message(error) });
        })
        .WithSummary("Réinitialiser le mot de passe avec un jeton reçu par e-mail")
        .Produces(200)
        .Produces(400);

        group.MapPost("/verify-email/request", async (ClaimsPrincipal principal, AccountRecoveryService recovery, CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();

            var (error, _) = await recovery.RequestEmailVerificationAsync(userId, ct);
            return error switch
            {
                AccountTokenError.None => Results.Accepted(value: new { message = "Un e-mail de vérification vient d'être envoyé." }),
                AccountTokenError.AlreadyVerified => Results.Ok(new { message = AccountRecoveryService.Message(error) }),
                _ => Results.BadRequest(new { message = AccountRecoveryService.Message(error) })
            };
        })
        .RequireAuthorization()
        .WithSummary("Envoyer un e-mail de vérification d'adresse")
        .Produces(202)
        .Produces(200)
        .Produces(400);

        group.MapPost("/verify-email/confirm", async (VerifyEmailRequest req, AccountRecoveryService recovery, CancellationToken ct) =>
        {
            var error = await recovery.ConfirmEmailVerificationAsync(req.Token, ct);
            return error == AccountTokenError.None
                ? Results.Ok(new { message = "Votre adresse e-mail est maintenant vérifiée." })
                : Results.BadRequest(new { message = AccountRecoveryService.Message(error) });
        })
        .WithSummary("Confirmer la vérification d'une adresse e-mail")
        .Produces(200)
        .Produces(400);
    }
}

public sealed record ForgotPasswordRequest([Required, EmailAddress] string Email);
public sealed record ResetPasswordRequest([Required] string Token, [Required, MinLength(8)] string NewPassword);
public sealed record VerifyEmailRequest([Required] string Token);
