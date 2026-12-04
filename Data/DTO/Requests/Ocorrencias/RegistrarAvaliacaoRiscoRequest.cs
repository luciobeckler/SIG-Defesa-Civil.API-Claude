using SIG_Defesa_Civil.API.Enums;
using System.ComponentModel.DataAnnotations;

namespace SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias
{
    /// <summary>
    /// Avaliação inicial de risco realizada pelo atendente/agente — Etapa 2.
    /// Ao registrar, o status da ocorrência avança para EM_AVALIACAO.
    /// </summary>
    public class RegistrarAvaliacaoRiscoRequest
    {
        /// <summary>
        /// Uma ou mais tipificações. Aceita os valores do catálogo padrão e as
        /// opções personalizadas criadas pelos usuários.
        /// </summary>
        [Required] public List<string> TipificacaoInicial { get; set; } = new();
        [Required] public GrauRisco GrauRiscoInicial { get; set; }

        /// <summary>
        /// IGNORADO. Quem abriu a avaliação vem do token. O campo continua aceito só
        /// para os APKs já instalados, que ainda o enviam, não receberem 400.
        /// </summary>
        public int AbertaPorUsuarioId { get; set; }

        /// <summary>Texto de requisição de documentos ao setor. Opcional.</summary>
        public string? RequisicaoSetorDocumento { get; set; }

        /// <summary>Marcar como emergência (atendimento prioritário).</summary>
        public bool Emergencia { get; set; } = false;
    }
}
