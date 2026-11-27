using System.Globalization;

namespace CP.Domain.Coupons;

/// <summary>Esito della classificazione di un coupon esterno: è un coupon partner? di che tipo? di quale utente WordPress?</summary>
public sealed record Classificazione(bool Affiliato, string? TipoAffiliato, int? IdProprietarioWordPress);

/// <summary>
/// Riconosce i coupon partner tra quelli di WooCommerce e Stripe dai meta del vecchio plugin (CCM) e del portale, con le
/// regole di <c>affiliate-coupons.ts</c> del vecchio portale. Gli altri coupon del negozio non entrano nel portale.
/// </summary>
public static class ClassificazioneCoupon
{
    private static readonly string[] ChiaviProprietario =
        ["_ccm_collaborator_user_id", "_ccm_partner_user_id", "collaborator_owner", "partner_owner", "code_owner", "affiliato_owner", "influencer_owner"];

    public static Classificazione WooCommerce(IReadOnlyDictionary<string, string?> meta)
    {
        var proprietario = ChiaviProprietario.Select(k => (Chiave: k, Id: InteroPositivo(meta.GetValueOrDefault(k)))).FirstOrDefault(x => x.Id is not null);
        var tipoCcm = (meta.GetValueOrDefault("_ccm_coupon_kind") ?? "").Trim().ToLowerInvariant();
        var tipoVecchio = (meta.GetValueOrDefault("tipo_di_retrocessione") ?? "").Trim().ToLowerInvariant();

        string? tipo = tipoCcm.Length > 0 ? tipoCcm : null;
        if (tipo is null && proprietario.Chiave?.Contains("influencer") == true) tipo = "influencer";
        if (tipo is null && proprietario.Chiave?.Contains("affiliato") == true) tipo = "affiliate";
        if (tipo is null && proprietario.Id is not null) tipo = "partner";
        if (tipo is null && tipoVecchio.Contains("influencer")) tipo = "influencer";
        if (tipo is null && tipoVecchio.Contains("affiliat")) tipo = "affiliate";
        if (tipo is null && tipoVecchio.Contains("partner")) tipo = "partner";

        var delPortale = meta.GetValueOrDefault("_consulens_managed_by") == "portal" && !string.IsNullOrWhiteSpace(meta.GetValueOrDefault("_consulens_coupon_id"));
        return new Classificazione(tipoCcm.Length > 0 || proprietario.Id is not null || tipo is not null || delPortale, tipo, proprietario.Id);
    }

    public static Classificazione Stripe(IReadOnlyDictionary<string, string> metadata)
    {
        var tipo = (metadata.GetValueOrDefault("affiliate_kind") ?? "").Trim().ToLowerInvariant();
        var affiliato = metadata.GetValueOrDefault("consulens_affiliate") == "1" || !string.IsNullOrEmpty(metadata.GetValueOrDefault("collaborator_id")) || tipo.Length > 0;
        return new Classificazione(affiliato, tipo.Length > 0 ? tipo : null, InteroPositivo(metadata.GetValueOrDefault("wordpress_user_id")));
    }

    /// <summary>Sconti per prodotto dai meta del CCM: oggetto o elenco con id → percentuale tra 0 e 100.</summary>
    public static Dictionary<int, decimal> ScontiProdotto(IEnumerable<KeyValuePair<string, string?>> valori)
    {
        var sconti = new Dictionary<int, decimal>();
        foreach (var (chiave, valore) in valori)
            if (int.TryParse(chiave, out var id) && id > 0
                && decimal.TryParse(valore, NumberStyles.Number, CultureInfo.InvariantCulture, out var p) && p > 0 && p <= 100)
                sconti[id] = p;
        return sconti;
    }

    public static int? InteroPositivo(string? valore) =>
        int.TryParse((valore ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}
