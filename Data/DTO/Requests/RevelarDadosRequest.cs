namespace SIG_Defesa_Civil.API.Data.DTO.Requests
{
    /// <summary>
    /// Request para revelação de dados sensíveis (endpoint específico)
    /// </summary>
    public class RevelarDadosRequest
    {
        // Não existe UsuarioId aqui, de propósito.
        //
        // Antes, quem pedia dizia no corpo quem era. Isso revelava CPF, RG, e-mail e
        // telefone para qualquer um, e — pior — gravava o acesso no log de LGPD em
        // nome do usuário informado, atribuindo a consulta a um servidor real.
        // A identidade vem do token, por ObterUsuarioIdInterno().

        /// <summary>
        /// Justificativa obrigatória para o acesso (compliance LGPD)
        /// </summary>
        public string Justificativa { get; set; } = string.Empty;
    }
}
