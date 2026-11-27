using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.Identity;

/// <summary>
/// Hash delle password di Identity, che riconosce anche gli hash bcrypt importati dal vecchio portale
/// (<c>$2a$</c>, <c>$2b$</c>, <c>$2y$</c>). Una password bcrypt corretta vale come accesso riuscito con
/// <see cref="PasswordVerificationResult.SuccessRehashNeeded"/>: Identity la riscrive subito nel proprio formato,
/// quindi nessuno deve reimpostarla e dopo il primo accesso non resta più nessun hash bcrypt.
/// </summary>
internal sealed class HasherPassword(IOptions<PasswordHasherOptions> opzioni) : IPasswordHasher<ApplicationUser>
{
    private readonly PasswordHasher<ApplicationUser> _identity = new(opzioni);

    public string HashPassword(ApplicationUser user, string password) => _identity.HashPassword(user, password);

    public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
    {
        if (!EBcrypt(hashedPassword)) return _identity.VerifyHashedPassword(user, hashedPassword, providedPassword);
        try
        {
            return BCrypt.Net.BCrypt.Verify(providedPassword, hashedPassword)
                ? PasswordVerificationResult.SuccessRehashNeeded
                : PasswordVerificationResult.Failed;
        }
        catch (Exception ex) when (ex is BCrypt.Net.SaltParseException or ArgumentException)
        {
            // Hash bcrypt rovinato (BCrypt.Net lancia l'una o l'altra a seconda del punto): come una password sbagliata,
            // invece di un errore della pagina di accesso.
            return PasswordVerificationResult.Failed;
        }
    }

    internal static bool EBcrypt(string hash) =>
        hash.StartsWith("$2a$", StringComparison.Ordinal) || hash.StartsWith("$2b$", StringComparison.Ordinal)
        || hash.StartsWith("$2y$", StringComparison.Ordinal);
}
