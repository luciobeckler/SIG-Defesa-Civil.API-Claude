namespace SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias
{
    public class CriarOcorrenciaUploadDto
    {
        public string Dados { get; set; }
        public IFormFile Comprovante { get; set; }
        public List<IFormFile>? Fotos { get; set; }

        // ── Anti-robô (só exigido na abertura anônima) ──────────────────────────
        // A equipe logada não passa por isso; ver DesafioAntiRoboService.

        /// <summary>Desafio emitido por GET /api/v1/ocorrencias/desafio.</summary>
        public string? Desafio { get; set; }

        /// <summary>Assinatura do desafio, devolvida junto com ele.</summary>
        public string? Assinatura { get; set; }

        /// <summary>Número encontrado pelo navegador que resolve o desafio.</summary>
        public string? Nonce { get; set; }

        /// <summary>
        /// Campo-isca. Fica invisível no formulário: pessoa não preenche, robô
        /// que preenche tudo preenche. Qualquer valor aqui recusa o envio.
        /// </summary>
        public string? Site { get; set; }
    }
}
