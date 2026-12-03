using SIG_Defesa_Civil.API.Enums;
using System.ComponentModel.DataAnnotations;

namespace SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias
{
    /// <summary>
    /// Agendamento de vistoria — Etapa 3.
    /// Registra data e turno. A equipe é designada em seguida, por
    /// <c>PUT /agendamentos/{id}/vistoriadores</c>, e é <b>obrigatória</b> antes de
    /// registrar a vistoria (Etapa 4) — o serviço recusa sem o vistoriador principal.
    /// Num re-agendamento, a equipe do ciclo anterior é herdada automaticamente.
    /// Criar um agendamento <b>cancela o ATIVO anterior</b>: só há um ciclo em aberto.
    /// Ao registrar, o status avança para VISTORIA_SOLICITADA.
    /// </summary>
    public class RegistrarAgendamentoVistoriaRequest
    {
        /// <summary>Data prevista para a visita.</summary>
        [Required] public DateOnly Data { get; set; }

        /// <summary>Turno preferencial da visita (Manhã ou Tarde).</summary>
        [Required] public TurnoVistoria Turno { get; set; }

        /// <summary>Observação opcional sobre o agendamento.</summary>
        public string? Observacao { get; set; }
    }

    /// <summary>
    /// Registro de uma tentativa adicional de comparecimento dentro de um agendamento.
    /// </summary>
    public class AdicionarTentativaRequest
    {
        [Required] public DateTime DataHoraTentativa { get; set; }

        /// <summary>Motivo da não realização na tentativa anterior (ex: "Morador ausente").</summary>
        public string? Observacao { get; set; }
    }
}
