using Microsoft.AspNetCore.Http;

namespace SIG_Defesa_Civil.API.Helper
{
    /// <summary>
    /// Confere arquivo recebido de fora antes de gravar em disco.
    /// </summary>
    /// <remarks>
    /// A abertura de ocorrência é pública: qualquer pessoa na internet envia arquivo
    /// por ela. Antes não havia conferência nenhuma — a extensão vinha do nome que o
    /// cliente mandou e era usada direto, então o servidor aceitava e guardava
    /// qualquer coisa, inclusive executável, e devolvia por uma URL estável. Na
    /// prática, um endereço do município virava hospedagem de arquivo arbitrário.
    ///
    /// A conferência é dupla de propósito. A extensão sozinha é só uma string
    /// escolhida por quem envia; os primeiros bytes dizem o que o arquivo é de fato.
    /// Exigir que as duas respostas combinem barra tanto o <c>.exe</c> declarado
    /// quanto o executável renomeado para <c>.jpg</c>.
    /// </remarks>
    public static class ValidadorArquivoUpload
    {
        /// <summary>10 MB por arquivo. O nginx ainda corta a requisição inteira em 20 MB.</summary>
        public const long TamanhoMaximoBytes = 10 * 1024 * 1024;

        /// <summary>
        /// Teto de fotos por ocorrência. Era ilimitado: um envio só podia carregar
        /// centenas de imagens até estourar o limite do nginx.
        /// </summary>
        public const int MaximoFotos = 15;

        /// <summary>
        /// O que a Defesa Civil precisa receber: foto do local e comprovante de
        /// residência. Nada mais tem motivo para entrar.
        /// </summary>
        private static readonly string[] ExtensoesAceitas =
            [".jpg", ".jpeg", ".png", ".webp", ".pdf"];

        /// <summary>
        /// Assinaturas de início de arquivo (magic bytes) por extensão aceita.
        /// JPEG: FF D8 FF · PNG: 89 50 4E 47 0D 0A 1A 0A · PDF: "%PDF-"
        /// WebP: "RIFF" nos bytes 0-3 e "WEBP" nos bytes 8-11, tratado à parte.
        /// </summary>
        private static readonly Dictionary<string, byte[][]> AssinaturasPorExtensao = new()
        {
            [".jpg"]  = [[0xFF, 0xD8, 0xFF]],
            [".jpeg"] = [[0xFF, 0xD8, 0xFF]],
            [".png"]  = [[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]],
            [".pdf"]  = [[0x25, 0x50, 0x44, 0x46, 0x2D]],
        };

        /// <summary>
        /// Valida um arquivo. Devolve <c>null</c> quando está tudo certo, ou a
        /// mensagem de recusa — já pronta para ir ao cidadão, sem detalhe interno.
        /// </summary>
        public static async Task<string?> ValidarAsync(IFormFile arquivo)
        {
            if (arquivo.Length == 0)
                return $"O arquivo '{NomeSeguro(arquivo.FileName)}' está vazio.";

            if (arquivo.Length > TamanhoMaximoBytes)
                return $"O arquivo '{NomeSeguro(arquivo.FileName)}' passa de 10 MB.";

            var extensao = Path.GetExtension(arquivo.FileName)?.ToLowerInvariant() ?? string.Empty;

            if (!ExtensoesAceitas.Contains(extensao))
                return $"Formato não aceito em '{NomeSeguro(arquivo.FileName)}'. " +
                       $"Envie imagem (JPG, PNG, WebP) ou PDF.";

            if (!await ConteudoCombinaComExtensaoAsync(arquivo, extensao))
                return $"O conteúdo de '{NomeSeguro(arquivo.FileName)}' não corresponde " +
                       $"à extensão do arquivo.";

            return null;
        }

        /// <summary>Lê o começo do arquivo e confere contra a assinatura esperada.</summary>
        private static async Task<bool> ConteudoCombinaComExtensaoAsync(IFormFile arquivo, string extensao)
        {
            // 12 bytes cobrem a maior conferência (WebP, que precisa do byte 11).
            var cabecalho = new byte[12];

            await using var fluxo = arquivo.OpenReadStream();
            var lidos = await fluxo.ReadAtLeastAsync(cabecalho, cabecalho.Length, throwOnEndOfStream: false);

            if (extensao == ".webp")
                return lidos >= 12
                    && cabecalho[0] == 0x52 && cabecalho[1] == 0x49   // R I
                    && cabecalho[2] == 0x46 && cabecalho[3] == 0x46   // F F
                    && cabecalho[8] == 0x57 && cabecalho[9] == 0x45   // W E
                    && cabecalho[10] == 0x42 && cabecalho[11] == 0x50; // B P

            if (!AssinaturasPorExtensao.TryGetValue(extensao, out var assinaturas))
                return false;

            return assinaturas.Any(assinatura =>
                lidos >= assinatura.Length &&
                assinatura.Select((b, i) => cabecalho[i] == b).All(igual => igual));
        }

        /// <summary>
        /// Nome do arquivo em forma segura para ecoar numa mensagem de erro: só o
        /// nome, sem caminho, truncado. Evita devolver ao cliente o que ele mandou
        /// com caminho embutido ou com texto longo demais.
        /// </summary>
        private static string NomeSeguro(string? nome)
        {
            var limpo = Path.GetFileName(nome ?? string.Empty);
            return limpo.Length > 60 ? limpo[..60] + "…" : limpo;
        }
    }
}
