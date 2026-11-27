using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.Identity;

/// <summary>
/// Link di "Password dimenticata?": vale 20 minuti, come nel vecchio portale. Gli inviti usano il provider predefinito
/// di Identity, che vale 3 giorni. Entrambi diventano inutilizzabili appena la password cambia (cambia il security stamp).
/// </summary>
public sealed class TokenRecuperoPassword(
    IDataProtectionProvider protezione,
    IOptions<OpzioniTokenRecuperoPassword> opzioni,
    ILogger<DataProtectorTokenProvider<ApplicationUser>> logger)
    : DataProtectorTokenProvider<ApplicationUser>(protezione, opzioni, logger)
{
    public const string Nome = "RecuperoPassword";
}

public sealed class OpzioniTokenRecuperoPassword : DataProtectionTokenProviderOptions
{
    public OpzioniTokenRecuperoPassword()
    {
        Name = TokenRecuperoPassword.Nome;
        TokenLifespan = TimeSpan.FromMinutes(20);
    }
}

public static class TokenAccesso
{
    /// <summary>Scopo del token degli inviti (provider predefinito di Identity, 3 giorni).</summary>
    public const string ScopoInvito = "Invito";
}
