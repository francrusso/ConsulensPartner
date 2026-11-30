using System.Text.Json;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CP.Infrastructure.Persistence;

internal static class ValoriJson
{
    private static readonly JsonSerializerOptions Opzioni = new();

    /// <summary>Un valore obbligatorio (record, dizionario) come testo JSON, confrontato per contenuto.</summary>
    public static PropertyBuilder<T> ComeJsonObbligatorio<T>(this PropertyBuilder<T> p) where T : class =>
        p.HasConversion(new ValueConverter<T, string>(
                v => JsonSerializer.Serialize(v, Opzioni),
                s => JsonSerializer.Deserialize<T>(s, Opzioni)!),
            new ValueComparer<T>(
                (a, b) => JsonSerializer.Serialize(a, Opzioni) == JsonSerializer.Serialize(b, Opzioni),
                v => JsonSerializer.Serialize(v, Opzioni).GetHashCode(),
                v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, Opzioni), Opzioni)!))
         .IsRequired();
}

internal sealed class CampagnaConfiguration : IEntityTypeConfiguration<Campagna>
{
    public void Configure(EntityTypeBuilder<Campagna> b)
    {
        b.ToTable("Campagne");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(Campagna.LunghezzaNome).IsRequired();
        b.Property(x => x.Configurazione).ComeJsonObbligatorio();
        b.Ignore(x => x.Utilizzabile);
        b.Ignore(x => x.Eliminato);
        b.HasOne<Collaboratore>().WithMany().HasForeignKey(x => x.PartnerId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.PartnerId);
    }
}

internal sealed class LottoCodiciConfiguration : IEntityTypeConfiguration<LottoCodici>
{
    public void Configure(EntityTypeBuilder<LottoCodici> b)
    {
        b.ToTable("LottiCodici");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(LottoCodici.LunghezzaNome).IsRequired();
        b.Ignore(x => x.Eliminato);
        b.HasOne<Campagna>().WithMany().HasForeignKey(x => x.CampagnaId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ConsegnaCodici>().WithMany().HasForeignKey(x => x.ConsegnaId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.CampagnaId, x.CreatoIl });
        b.HasIndex(x => x.ConsegnaId);
    }
}

internal sealed class CodiceCampagnaConfiguration : IEntityTypeConfiguration<CodiceCampagna>
{
    public void Configure(EntityTypeBuilder<CodiceCampagna> b)
    {
        b.ToTable("CodiciCampagna");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Impronta).HasMaxLength(64).IsFixedLength().IsRequired();
        b.Property(x => x.Etichetta).HasMaxLength(40).IsRequired();
        b.Property(x => x.CodiceProtetto).HasMaxLength(600);
        b.Property(x => x.Nota).HasMaxLength(CodiceCampagna.LunghezzaNota).IsRequired();
        b.Property(x => x.ErroreTag).HasMaxLength(CodiceCampagna.LunghezzaErroreTag);
        b.Property(x => x.RichiestaQuestionario).HasMaxLength(40);
        b.Property(x => x.RegimeQuestionario).HasMaxLength(20);
        b.Ignore(x => x.Usato);
        b.Ignore(x => x.Eliminato);
        // L'ultima lettura dal plugin, in colonne: prove e acquisti si filtrano e paginano nel database.
        b.ComplexProperty(x => x.Utilizzo, u =>
        {
            u.Property(x => x.ClienteNome).HasMaxLength(200);
            u.Property(x => x.ClienteNomeProprio).HasMaxLength(120);
            u.Property(x => x.ClienteCognome).HasMaxLength(120);
            u.Property(x => x.ClienteEmail).HasMaxLength(320);
            u.Property(x => x.Regime).HasMaxLength(40);
            u.Property(x => x.TipoRichiesta).HasMaxLength(120);
            u.Property(x => x.InizioProva).HasMaxLength(40);
            u.Property(x => x.FineProva).HasMaxLength(40);
            u.Property(x => x.StatoOrdineProva).HasMaxLength(40);
            u.Property(x => x.StatoOrdinePiano).HasMaxLength(40);
            u.Property(x => x.TotaleProva).HasMaxLength(40);
            u.Property(x => x.TotalePiano).HasMaxLength(40);
            u.Property(x => x.ScadeIl).HasMaxLength(40);
        });
        b.HasOne<LottoCodici>().WithMany().HasForeignKey(x => x.LottoId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Impronta).IsUnique();
        b.HasIndex(x => new { x.LottoId, x.CreatoIl });
        b.HasIndex(x => new { x.TagCliente, x.ProssimoTentativoTag });
    }
}

internal sealed class ConsegnaCodiciConfiguration : IEntityTypeConfiguration<ConsegnaCodici>
{
    public void Configure(EntityTypeBuilder<ConsegnaCodici> b)
    {
        b.ToTable("ConsegneCodici");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Nome).HasMaxLength(ConsegnaCodici.LunghezzaNome).IsRequired();
        b.Property(x => x.Ripartizione).ComeJsonObbligatorio();
        b.Ignore(x => x.Totale);
        b.HasOne<Campagna>().WithMany().HasForeignKey(x => x.CampagnaId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.CampagnaId);
    }
}

internal sealed class OperazioneCampagnaConfiguration : IEntityTypeConfiguration<OperazioneCampagna>
{
    public void Configure(EntityTypeBuilder<OperazioneCampagna> b)
    {
        b.ToTable("OperazioniCampagna");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Valori).ComeJsonObbligatorio();
        b.Property(x => x.UltimoErrore).HasMaxLength(1000);
        b.HasOne<Campagna>().WithMany().HasForeignKey(x => x.CampagnaId).OnDelete(DeleteBehavior.Restrict);
        // Una sola modifica in attesa per campagna (al posto dell'advisory lock del vecchio portale).
        b.HasIndex(x => x.CampagnaId).IsUnique().HasFilter("[Stato] = 'InAttesa'").HasDatabaseName("IX_OperazioniCampagna_UnaInAttesa");
        b.HasIndex(x => new { x.CampagnaId, x.Stato });
    }
}
