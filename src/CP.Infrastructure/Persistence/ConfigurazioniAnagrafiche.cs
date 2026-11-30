using System.Text.Json;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CP.Infrastructure.Persistence;

/// <summary>
/// Elenchi piccoli dentro un'entità (sezioni del portale, destinatari, varianti di fatturazione, storico dei rinnovi)
/// salvati come testo JSON in una colonna: si leggono sempre con l'entità e non servono nelle query.
/// </summary>
internal static class ColonneJson
{
    private static readonly JsonSerializerOptions Opzioni = new();

    public static PropertyBuilder<List<T>> ComeJson<T>(this PropertyBuilder<List<T>> p) =>
        p.HasConversion(new ValueConverter<List<T>, string>(
                v => JsonSerializer.Serialize(v, Opzioni),
                s => JsonSerializer.Deserialize<List<T>>(s, Opzioni) ?? new List<T>()),
            new ValueComparer<List<T>>(
                (a, b) => a!.SequenceEqual(b!),
                v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x)),
                v => v.ToList()))
         .IsRequired();
}

internal sealed class CollaboratoreConfiguration : IEntityTypeConfiguration<Collaboratore>
{
    public void Configure(EntityTypeBuilder<Collaboratore> b)
    {
        b.ToTable("Collaboratori");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(Collaboratore.LunghezzaNome).IsRequired();
        b.Property(x => x.Email).HasMaxLength(Collaboratore.LunghezzaEmail).IsRequired();
        b.Property(x => x.SlugTracciamento).HasMaxLength(Collaboratore.LunghezzaSlug);
        b.Property(x => x.Sezioni).ComeJson().HasMaxLength(200);
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.SuperioreId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Email).IsUnique();
        b.HasIndex(x => x.SlugTracciamento).IsUnique();
        b.HasIndex(x => x.IdUtenteWordPress).IsUnique();
        b.HasIndex(x => x.SuperioreId);
    }
}

internal sealed class ClicLinkConfiguration : IEntityTypeConfiguration<ClicLink>
{
    public void Configure(EntityTypeBuilder<ClicLink> b)
    {
        b.ToTable("ClicLink");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Destinazione).HasMaxLength(ClicLink.LunghezzaDestinazione).IsRequired();
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.CollaboratoreId, x.Destinazione, x.Giorno }).IsUnique();
    }
}

internal sealed class RegolaEconomicaConfiguration : IEntityTypeConfiguration<RegolaEconomica>
{
    public void Configure(EntityTypeBuilder<RegolaEconomica> b)
    {
        b.ToTable("RegoleEconomiche");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(RegolaEconomica.LunghezzaNome).IsRequired();
        b.Property(x => x.Valuta).HasMaxLength(3).IsRequired();
        b.Property(x => x.Percentuale).HasPrecision(7, 4);
        // Percentuale (4 decimali) o importo (2) a seconda del tipo.
        b.Property(x => x.ValoreRinnovo).HasPrecision(12, 4);
        b.OwnsMany(x => x.Righe, r =>
        {
            r.ToTable("RegoleEconomicheRighe");
            r.WithOwner().HasForeignKey("RegolaEconomicaId");
            r.HasKey(x => x.Id);
            r.Property(x => x.Id).ValueGeneratedNever();
            r.Property(x => x.NomeProdotto).HasMaxLength(300).IsRequired();
            r.Property(x => x.NomeVariante).HasMaxLength(300).IsRequired();
            r.Property(x => x.ServizioChiave).HasMaxLength(140).IsRequired();
            r.Property(x => x.ServizioNome).HasMaxLength(180).IsRequired();
            r.Property(x => x.ServizioCategoria).HasMaxLength(120).IsRequired();
            r.Property(x => x.VariantiFatturazione).ComeJson();
            r.OwnsOne(x => x.Importi);
            r.Navigation(x => x.Importi).IsRequired();
        });
        b.Navigation(x => x.Righe).AutoInclude();
    }
}

internal sealed class ContrattoConfiguration : IEntityTypeConfiguration<Contratto>
{
    public void Configure(EntityTypeBuilder<Contratto> b)
    {
        b.ToTable("Contratti");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Numero).HasMaxLength(Contratto.LunghezzaNumero).IsRequired();
        b.Property(x => x.Tipo).HasMaxLength(Contratto.LunghezzaTipo).IsRequired();
        b.Property(x => x.FileFirmato).HasMaxLength(200);
        b.Property(x => x.StoricoRinnovi).ComeJson();
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<RegolaEconomica>().WithMany().HasForeignKey(x => x.RegolaEconomicaId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Numero).IsUnique();
        b.HasIndex(x => x.CollaboratoreId);
        b.HasIndex(x => x.RegolaEconomicaId);
    }
}

internal sealed class MaterialeConfiguration : IEntityTypeConfiguration<Materiale>
{
    public void Configure(EntityTypeBuilder<Materiale> b)
    {
        b.ToTable("Materiali");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Titolo).HasMaxLength(Materiale.LunghezzaTitolo).IsRequired();
        b.Property(x => x.Categoria).HasMaxLength(Materiale.LunghezzaCategoria).IsRequired();
        b.Property(x => x.Versione).HasMaxLength(Materiale.LunghezzaVersione);
        b.Property(x => x.LinkEsterno).HasMaxLength(2000);
        b.Property(x => x.Destinatari).ComeJson();
        b.OwnsOne(x => x.File, f =>
        {
            f.Property(x => x.Chiave).HasMaxLength(200);
            f.Property(x => x.NomeOriginale).HasMaxLength(255);
            f.Property(x => x.TipoMime).HasMaxLength(160);
        });
        b.HasIndex(x => x.Categoria);
        b.HasIndex(x => x.Attivo);
    }
}

internal sealed class SegnalazioneConfiguration : IEntityTypeConfiguration<Segnalazione>
{
    public void Configure(EntityTypeBuilder<Segnalazione> b)
    {
        b.ToTable("Segnalazioni");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(120).IsRequired();
        b.Property(x => x.Cognome).HasMaxLength(120).IsRequired();
        b.Property(x => x.Email).HasMaxLength(320).IsRequired();
        b.Property(x => x.Telefono).HasMaxLength(60);
        b.Property(x => x.Azienda).HasMaxLength(180);
        b.Property(x => x.PartitaIva).HasMaxLength(40);
        b.Property(x => x.Servizio).HasMaxLength(180).IsRequired();
        b.Property(x => x.ErroreInvio).HasMaxLength(500);
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CP.Domain.Coupons.Coupon>().WithMany().HasForeignKey(x => x.CouponId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.CollaboratoreId);
        b.HasIndex(x => x.CouponId);
        b.HasIndex(x => x.Stato);
        b.HasIndex(x => x.CreatoIl);
    }
}
