
using GPOE26.ServiceDefaults.Storage;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Cours.Service
{
    /// <summary>
    /// Service d'extraction de texte depuis un PDF via la librairie PdfPig.
    ///
    /// PdfPig est 100% .NET, pas de dépendance native, fonctionne partout.
    /// C'est lui qui transforme un PDF en texte brut que le LLM peut lire.
    ///
    /// Flux :
    ///   Client uploade PDF → PdfExtractorService extrait le texte
    ///   → ExtractedText stocké en DB → Chat service envoie au LLM
    /// </summary>
    public class PdfExtractorService(IObjectStorage? storage = null)
    {
        /// <summary>
        /// Extrait tout le texte d'un PDF depuis un stream.
        /// Utilisé lors de l'upload : on lit le fichier en mémoire et on extrait.
        /// </summary>
        public string ExtractText(Stream pdfStream)
        {
            using var document = PdfDocument.Open(pdfStream);
            var sb = new System.Text.StringBuilder();

            foreach (Page page in document.GetPages())
            {
                sb.AppendLine(page.Text);
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// Extrait le texte depuis un fichier déjà enregistré sur le disque.
        /// Utilisé si on a besoin de ré-extraire sans re-upload.
        /// </summary>
        public string ExtractTextFromPath(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            return ExtractText(stream);
        }

        /// <summary>
        /// Sauvegarde le PDF via <see cref="IObjectStorage"/> (disque local ou S3/R2/MinIO, lot C13)
        /// et retourne sa clé relative (ex. uploads/cours/&lt;guid&gt;.pdf).
        /// </summary>
        public async Task<string> SavePdfAsync(IFormFile file, string uploadFolder, CancellationToken ct = default)
        {
            var fileName = $"{Guid.NewGuid()}.pdf";
            var key = $"uploads/cours/{fileName}";

            if (storage is not null)
            {
                await using var input = file.OpenReadStream();
                await storage.PutAsync(key, input, "application/pdf", ct);
                return key;
            }

            Directory.CreateDirectory(uploadFolder);
            var filePath = Path.Combine(uploadFolder, fileName);
            await using var stream = File.Create(filePath);
            await file.CopyToAsync(stream, ct);
            return key;
        }

        public Task<Stream?> OpenPdfAsync(string key, CancellationToken ct = default) =>
            storage is not null ? storage.OpenReadAsync(key, ct) : Task.FromResult<Stream?>(null);

        public Task DeletePdfAsync(string key, CancellationToken ct = default) =>
            storage is not null ? storage.DeleteAsync(key, ct) : Task.CompletedTask;
    }
}
