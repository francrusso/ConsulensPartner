namespace CP.Domain.Common;

/// <summary>Violazione di una regola di dominio (messaggio pensato per l'utente).</summary>
public sealed class DomainException(string message) : Exception(message);

internal static class Guard
{
    public static string NotEmpty(string? value, string campo)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new DomainException($"Il campo '{campo}' è obbligatorio.");
        return value.Trim();
    }

    /// <summary>Testo obbligatorio di al massimo <paramref name="massimo"/> caratteri, senza spazi ai lati.</summary>
    public static string Testo(string? value, string campo, int massimo)
    {
        var testo = NotEmpty(value, campo);
        if (testo.Length > massimo)
            throw new DomainException($"Il campo '{campo}' può avere al massimo {massimo} caratteri.");
        return testo;
    }

    /// <summary>Testo facoltativo: senza spazi ai lati, null se vuoto.</summary>
    public static string? Facoltativo(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
