using System.Text.Json;
using CP.Domain.Collaboratori;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CP.Infrastructure.Persistence;

internal static class OggettiJson
{
    private static readonly JsonSerializerOptions Opzioni = new();

    /// <summary>Un oggetto facoltativo come testo JSON, confrontato per contenuto.</summary>
    public static PropertyBuilder<T?> ComeJson<T>(this PropertyBuilder<T?> p) where T : class =>
        p.HasConversion(new ValueConverter<T?, string?>(
                v => v == null ? null : JsonSerializer.Serialize(v, Opzioni),
                s => s == null ? null : JsonSerializer.Deserialize<T>(s, Opzioni)),
            new ValueComparer<T?>(
                (a, b) => JsonSerializer.Serialize(a, Opzioni) == JsonSerializer.Serialize(b, Opzioni),
                v => JsonSerializer.Serialize(v, Opzioni).GetHashCode(),
                v => v == null ? null : JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, Opzioni), Opzioni)));

    /// <summary>Un elenco come testo JSON, confrontato per contenuto (anche quando gli elementi contengono altri elenchi).</summary>
    public static PropertyBuilder<List<T>> ComeJsonProfondo<T>(this PropertyBuilder<List<T>> p) =>
        p.HasConversion(new ValueConverter<List<T>, string>(
                v => JsonSerializer.Serialize(v, Opzioni),
                s => JsonSerializer.Deserialize<List<T>>(s, Opzioni) ?? new List<T>()),
            new ValueComparer<List<T>>(
                (a, b) => JsonSerializer.Serialize(a, Opzioni) == JsonSerializer.Serialize(b, Opzioni),
                v => JsonSerializer.Serialize(v, Opzioni).GetHashCode(),
                v => JsonSerializer.Deserialize<List<T>>(JsonSerializer.Serialize(v, Opzioni), Opzioni)!))
         .IsRequired();
}

internal sealed class VenditaConfiguration : IEntityTypeConfiguration<Vendita>
{
    public void Configure(EntityTypeBuilder<Vendita> b)
    {
        b.ToTable("Vendite");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.IdEsterno).HasMaxLength(255).IsRequired();
        b.Property(x => x.EmailCliente).HasMaxLength(320);
        b.Property(x => x.NomeCliente).HasMaxLength(180);
        b.Property(x => x.Valuta).HasMaxLength(3).IsRequired();
        b.Property(x => x.Stato).HasMaxLength(60).IsRequired();
        b.Property(x => x.AbbonamentoStripe).HasMaxLength(255);
        b.Property(x => x.PagamentoStripe).HasMaxLength(255);
        b.Property(x => x.Righe).ComeJsonProfondo();
        b.Property(x => x.Periodi).ComeJsonProfondo();
        b.Property(x => x.Attribuzioni).ComeJsonProfondo();
        b.Property(x => x.AttribuzioneManuale).ComeJson();
        b.Ignore(x => x.QuotaRimborsata);
        b.Ignore(x => x.DataCompetenza);
        b.Ignore(x => x.Pagabile);
        b.Ignore(x => x.Chiusa);
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Coupon>().WithMany().HasForeignKey(x => x.CouponId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.Piattaforma, x.IdEsterno }).IsUnique();
        b.HasIndex(x => x.CollaboratoreId);
        b.HasIndex(x => x.CouponId);
        b.HasIndex(x => x.PagamentoStripe);
        b.HasIndex(x => x.AbbonamentoStripe);
        b.HasIndex(x => x.CreatoIl);
    }
}

internal sealed class CommissioneConfiguration : IEntityTypeConfiguration<Commissione>
{
    public void Configure(EntityTypeBuilder<Commissione> b)
    {
        b.ToTable("Commissioni");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Valuta).HasMaxLength(3).IsRequired();
        b.Property(x => x.Motivo).HasMaxLength(2000);
        b.Property(x => x.Dettaglio).ComeJson();
        b.Property(x => x.RiferimentoStorno).HasMaxLength(255);
        b.Property(x => x.RiferimentoPagamento).HasMaxLength(Commissione.LunghezzaRiferimento);
        b.Property(x => x.NotePagamento).HasMaxLength(1000);
        b.Ignore(x => x.Bloccata);
        b.Ignore(x => x.Automatica);
        b.Ignore(x => x.ImportoOriginale);
        b.HasOne<Vendita>().WithMany().HasForeignKey(x => x.VenditaId).OnDelete(DeleteBehavior.SetNull);
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.BeneficiarioId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<RegolaEconomica>().WithMany().HasForeignKey(x => x.RegolaEconomicaId).OnDelete(DeleteBehavior.SetNull);
        // Una commissione per vendita e beneficiario (le rettifiche non hanno vendita).
        b.HasIndex(x => new { x.VenditaId, x.BeneficiarioId }).IsUnique();
        b.HasIndex(x => new { x.BeneficiarioId, x.Stato, x.CreatoIl });
        b.HasIndex(x => x.Stato);
        b.HasIndex(x => x.StornoDiId);
        b.HasIndex(x => new { x.BeneficiarioId, x.RiferimentoStorno });
        b.HasIndex(x => x.RegolaEconomicaId);
    }
}

internal sealed class CursoreSincronizzazioneConfiguration : IEntityTypeConfiguration<CursoreSincronizzazione>
{
    public void Configure(EntityTypeBuilder<CursoreSincronizzazione> b)
    {
        b.ToTable("CursoriSincronizzazione");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Risorsa).HasMaxLength(80).IsRequired();
        b.HasIndex(x => new { x.Piattaforma, x.Risorsa }).IsUnique();
    }
}

internal sealed class VenditaDaRiprovareConfiguration : IEntityTypeConfiguration<VenditaDaRiprovare>
{
    public void Configure(EntityTypeBuilder<VenditaDaRiprovare> b)
    {
        b.ToTable("VenditeDaRiprovare");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.IdEsterno).HasMaxLength(255).IsRequired();
        b.Property(x => x.Errore).HasMaxLength(1000).IsRequired();
        b.HasIndex(x => new { x.Piattaforma, x.IdEsterno }).IsUnique();
    }
}
