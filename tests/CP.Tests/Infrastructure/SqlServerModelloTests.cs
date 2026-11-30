using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CP.Tests.Infrastructure;

/// <summary>
/// Il portale gira in locale su SQLite, in produzione su SQL Server (fase 8). Queste regole SQL Server le applica solo al
/// momento di creare lo schema: si controllano qui sul modello, senza un server.
/// </summary>
public sealed class SqlServerModelloTests
{
    private static IRelationalModel Modello()
    {
        var opzioni = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=nessuno;Database=prova;TrustServerCertificate=True").Options;
        using var db = new AppDbContext(opzioni);
        return db.GetService<IDesignTimeModel>().Model.GetRelationalModel();
    }

    [Fact]
    public void Lo_script_di_creazione_per_SQL_Server_si_genera()
    {
        var opzioni = new DbContextOptionsBuilder<AppDbContext>().UseSqlServer("Server=nessuno;Database=prova;TrustServerCertificate=True").Options;
        using var db = new AppDbContext(opzioni);
        Assert.Contains("CREATE TABLE", db.Database.GenerateCreateScript());
    }

    [Fact]
    public void Nessuna_chiave_o_indice_su_colonne_senza_lunghezza()
    {
        // SQL Server non indicizza nvarchar(max) e varbinary(max): "is of a type that is invalid for use as a key column in an index".
        var tabelle = Modello().Tables.ToList();
        Assert.True(tabelle.Sum(t => t.Indexes.Count()) > 20, "Il controllo deve vedere gli indici del modello.");
        var errori = new List<string>();
        foreach (var t in tabelle)
        {
            var chiavi = t.Indexes.Select(i => (i.Name, i.Columns))
                .Concat(t.UniqueConstraints.Select(u => (u.Name, u.Columns)));
            foreach (var (nome, colonne) in chiavi)
                foreach (var c in colonne.Where(c => c.StoreType.EndsWith("(max)", StringComparison.OrdinalIgnoreCase)))
                    errori.Add($"{t.Name}.{c.Name} ({c.StoreType}) in {nome}");
        }
        Assert.Empty(errori);
    }

    [Fact]
    public void Nessun_percorso_doppio_o_circolare_di_cancellazioni_a_cascata()
    {
        // SQL Server rifiuta una chiave esterna "may cause cycles or multiple cascade paths": da una tabella non si può
        // arrivare alla stessa tabella con due catene di ON DELETE CASCADE, né tornare a sé stessa.
        var figli = Modello().Tables.SelectMany(t => t.ForeignKeyConstraints)
            .Where(f => f.OnDeleteAction == ReferentialAction.Cascade)
            .GroupBy(f => f.PrincipalTable.Name).ToDictionary(g => g.Key, g => g.Select(f => f.Table.Name).ToList());
        // Quasi tutte le chiavi del portale sono senza cascata; ci sono almeno quelle di Identity (utenti e ruoli).
        Assert.True(figli.ContainsKey("AspNetUsers"), "Il controllo deve vedere le cancellazioni a cascata del modello.");
        var errori = new List<string>();
        foreach (var radice in figli.Keys)
        {
            var percorsi = new Dictionary<string, int>();
            void Visita(string tabella, int profondita)
            {
                if (profondita > 20) { errori.Add($"ciclo da {radice}"); return; }
                foreach (var figlio in figli.GetValueOrDefault(tabella) ?? [])
                {
                    percorsi[figlio] = percorsi.GetValueOrDefault(figlio) + 1;
                    Visita(figlio, profondita + 1);
                }
            }
            Visita(radice, 0);
            errori.AddRange(percorsi.Where(p => p.Value > 1 || p.Key == radice).Select(p => $"{radice} → {p.Key}: {p.Value} percorsi"));
        }
        Assert.Empty(errori.Distinct());
    }
}
