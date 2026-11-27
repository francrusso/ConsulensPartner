using System.Text.Json;
using CP.Domain.Collaboratori;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CP.Infrastructure.Persistence;

internal static class DizionariJson
{
    /// <summary>Sconti per prodotto (id → %) come testo JSON.</summary>
    public static PropertyBuilder<Dictionary<int, decimal>> ComeJson(this PropertyBuilder<Dictionary<int, decimal>> p) =>
        p.HasConversion(new ValueConverter<Dictionary<int, decimal>, string>(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                s => JsonSerializer.Deserialize<Dictionary<int, decimal>>(s, (JsonSerializerOptions?)null) ?? new Dictionary<int, decimal>()),
            new ValueComparer<Dictionary<int, decimal>>(
                (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x.Key, x.Value)),
                v => new Dictionary<int, decimal>(v)))
         .IsRequired();
}

internal sealed class CouponConfiguration : IEntityTypeConfiguration<Coupon>
{
    public void Configure(EntityTypeBuilder<Coupon> b)
    {
        b.ToTable("Coupon");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Codice).HasMaxLength(Coupon.LunghezzaCodice).IsRequired();
        b.Property(x => x.TipoAffiliato).HasMaxLength(80);
        b.Property(x => x.Valuta).HasMaxLength(3).IsRequired();
        b.Property(x => x.ScontiProdotto).ComeJson();
        b.Property(x => x.ScontiProdottoRinnovi).ComeJson();
        b.Property(x => x.ProdottiInclusi).ComeJson();
        b.Property(x => x.ProdottiEsclusi).ComeJson();
        b.Property(x => x.ProdottiStripe).ComeJson();
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.ProprietarioId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Codice).IsUnique();
        b.HasIndex(x => x.ProprietarioId);
        b.HasIndex(x => x.IdProprietarioWordPress);

        // Associati in una tabella propria: il motore cerca le vendite dei coupon a cui un collaboratore è associato.
        b.OwnsMany(x => x.Associati, a =>
        {
            a.ToTable("CouponAssociati");
            a.WithOwner().HasForeignKey("CouponId");
            a.HasKey("CouponId", nameof(AssociazioneCoupon.CollaboratoreId));
            a.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Restrict);
            a.HasIndex(x => x.CollaboratoreId);
        });
        b.OwnsMany(x => x.Collegamenti, c =>
        {
            c.ToTable("CouponPiattaforme");
            c.WithOwner().HasForeignKey("CouponId");
            c.HasKey(x => x.Id);
            c.Property(x => x.Id).ValueGeneratedNever();
            c.Property(x => x.IdEsterno).HasMaxLength(255);
            c.Property(x => x.IdCodicePromozionale).HasMaxLength(255);
            c.Property(x => x.Errore).HasMaxLength(1000);
            c.HasIndex("CouponId", nameof(CollegamentoPiattaforma.Piattaforma)).IsUnique();
            c.HasIndex(x => x.IdCodicePromozionale);
        });
        b.Navigation(x => x.Associati).AutoInclude();
        b.Navigation(x => x.Collegamenti).AutoInclude();
    }
}

internal sealed class EventoWebhookConfiguration : IEntityTypeConfiguration<EventoWebhook>
{
    public void Configure(EntityTypeBuilder<EventoWebhook> b)
    {
        b.ToTable("EventiWebhook");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.IdEsterno).HasMaxLength(255).IsRequired();
        b.Property(x => x.Tipo).HasMaxLength(160).IsRequired();
        b.Property(x => x.Payload).IsRequired();
        b.Property(x => x.UltimoErrore).HasMaxLength(1000);
        b.HasIndex(x => new { x.Piattaforma, x.IdEsterno }).IsUnique();
        b.HasIndex(x => x.Stato);
        b.HasIndex(x => x.RicevutoIl);
    }
}
