using SIG_Defesa_Civil.API.Data.Entities.Tabelas.Ocorrencia;
using SIG_Defesa_Civil.API.Enums;
using System.ComponentModel.DataAnnotations.Schema;

namespace SIG_Defesa_Civil.API.Data.Models.Tabelas
{
    [Table("log_acesso_lgpd")]
    public class LogAcessoLgpd
    {
        public int Id { get; set; }

        /// <summary>
        /// Colaborador responsável pela ação. Nulo quando a ação partiu do portal
        /// público (abertura pelo cidadão), onde não há usuário autenticado.
        /// </summary>
        public int? UsuarioId { get; set; }
        public int? OcorrenciaId { get; set; }
        public int? ArquivoId { get; set; }

        public AcaoLgpd Acao { get; set; }
        public string? IpOrigem { get; set; }

        /// <summary>
        /// User-Agent real de quem fez o acesso. A justificativa era gravada aqui,
        /// o que perdia o dado técnico e deixava a auditoria sem como distinguir
        /// de onde partiu o acesso.
        /// </summary>
        public string? UserAgent { get; set; }

        /// <summary>
        /// Motivo declarado para ver dado pessoal sem máscara (exigência da LGPD).
        /// Preenchido na revelação de dados sensíveis; nulo nas demais ações.
        /// </summary>
        public string? Justificativa { get; set; }
        public DateTime RegistradoEm { get; set; } = DateTime.UtcNow;

        // Navegação
        public Usuario? Usuario { get; set; }
        public Ocorrencia? Ocorrencia { get; set; }
        public Arquivo? Arquivo { get; set; }
    }
}
