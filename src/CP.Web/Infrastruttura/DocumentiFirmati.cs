using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using CP.Domain.Materiali;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Contratti firmati: un PDF, oppure un PDF firmato digitalmente in formato CAdES (<c>.p7m</c>), cioè una busta PKCS#7
/// che contiene il PDF e la firma. Il <c>.p7m</c> si conserva così com'è, perché è la firma ad avere valore; il PDF che
/// contiene serve solo per leggerlo (analisi del contratto) e per controllare che il file sia quello che dice di essere.
/// </summary>
public static class DocumentiFirmati
{
    public const string EstensioneP7m = ".p7m";
    public const string TipoP7m = "application/pkcs7-mime";

    public static bool FirmatoDigitalmente(string? chiave) => chiave?.EndsWith(EstensioneP7m, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Il PDF dentro un file <c>.p7m</c> (DER, o lo stesso in Base64), oppure null se il file non è una busta firmata con
    /// un PDF dentro. Non verifica la catena dei certificati: quello lo fa chi apre il file con un programma di firma.
    /// </summary>
    public static byte[]? PdfDaP7m(byte[] contenuto)
    {
        foreach (var candidato in Forme(contenuto))
        {
            try
            {
                var busta = new SignedCms();
                busta.Decode(candidato);
                var interno = busta.ContentInfo.Content;
                if (busta.SignerInfos.Count > 0 && FormatiMateriale.FirmaPdf(interno)) return interno;
            }
            catch (CryptographicException) { }
        }
        return null;
    }

    /// <summary>Il PDF da leggere: il file stesso se è un PDF, quello dentro la busta se è un <c>.p7m</c>, altrimenti null.</summary>
    public static byte[]? PdfLeggibile(byte[] contenuto) => FormatiMateriale.FirmaPdf(contenuto) ? contenuto : PdfDaP7m(contenuto);

    private static IEnumerable<byte[]> Forme(byte[] contenuto)
    {
        if (contenuto.Length > 0 && contenuto[0] == 0x30) yield return contenuto;
        // Alcuni programmi di firma salvano il .p7m in Base64, a volte con le righe "-----BEGIN PKCS7-----".
        if (contenuto.Length is > 0 and < 30 * 1024 * 1024)
        {
            var testo = Encoding.ASCII.GetString(contenuto);
            var righe = testo.Split('\n').Select(r => r.Trim()).Where(r => r.Length > 0 && !r.StartsWith("-----", StringComparison.Ordinal));
            byte[]? decodificato = null;
            try { decodificato = Convert.FromBase64String(string.Concat(righe)); }
            catch (FormatException) { }
            if (decodificato is { Length: > 0 } && decodificato[0] == 0x30) yield return decodificato;
        }
    }
}
