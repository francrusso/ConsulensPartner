using CP.Domain.Registro;
using CP.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CP.Infrastructure.Persistence;

// Mapping delle entità. Gli Id nascono nel dominio (ValueGeneratedNever); tra entità diverse solo chiavi esterne.

internal sealed class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    public void Configure(EntityTypeBuilder<ApplicationUser> b)
    {
        b.Property(x => x.Nome).HasMaxLength(ApplicationUser.LunghezzaNome).IsRequired();
        // Al massimo un accesso per collaboratore. Su SQL Server EF aggiunge da sé il filtro "IS NOT NULL" (lo staff non ha collaboratore).
        b.HasIndex(x => x.CollaboratoreId).IsUnique();
        b.HasOne<CP.Domain.Collaboratori.Collaboratore>().WithMany().HasForeignKey(x => x.CollaboratoreId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class VoceRegistroConfiguration : IEntityTypeConfiguration<VoceRegistro>
{
    public void Configure(EntityTypeBuilder<VoceRegistro> b)
    {
        b.ToTable("Registro");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Azione).HasMaxLength(VoceRegistro.LunghezzaAzione).IsRequired();
        b.Property(x => x.TipoOggetto).HasMaxLength(VoceRegistro.LunghezzaTipo).IsRequired();
        b.Property(x => x.OggettoId).HasMaxLength(64);
        b.Property(x => x.AutoreId).HasMaxLength(450);
        b.Property(x => x.AutoreEmail).HasMaxLength(256);
        b.Property(x => x.Ip).HasMaxLength(64);
        b.HasIndex(x => x.Data);
        b.HasIndex(x => new { x.TipoOggetto, x.OggettoId });
        b.HasIndex(x => x.AutoreId);
    }
}
