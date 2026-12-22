using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using SIG_Defesa_Civil.API.Extensions;
using SIG_Defesa_Civil.API.Helper;
using Microsoft.AspNetCore.Mvc;
using SIG_Defesa_Civil.API.Data.DTO.Requests;
using SIG_Defesa_Civil.API.Data.DTO.Requests.Arquivos;
using SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Arquivos;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Ocorrencias;
using SIG_Defesa_Civil.API.Enums;
using SIG_Defesa_Civil.API.Exceptions;
using SIG_Defesa_Civil.API.Services;
using SIG_Defesa_Civil.API.Services.Ocorrencia;
using SIG_Defesa_Civil.API.Services.Relatorio;
using SIG_Defesa_Civil.API.Services.Storage;
using System.Text.Json;

namespace SIG_Defesa_Civil.API.Controllers
{
    [ApiController]
    [Route("api/v1/ocorrencias")]
    // Fechado por padrao. O que e legitimamente publico leva [AllowAnonymous]
    // explicito na acao — e so a abertura e o acompanhamento do cidadao sao.
    [Authorize]
    [Produces("application/json")]
    public class OcorrenciaController : DefesaCivilBaseController
    {
        private readonly IOcorrenciaService _ocorrenciaService;
        private readonly IStorageService _storageService;
        private readonly IRelatorioService _relatorioService;
        private readonly IExportacaoOcorrenciaService _exportacaoService;
        private readonly ILogger<OcorrenciaController> _logger;

        public OcorrenciaController(
            IOcorrenciaService ocorrenciaService,
            IStorageService storageService,
            IRelatorioService relatorioService,
            IExportacaoOcorrenciaService exportacaoService,
            ILogger<OcorrenciaController> logger)
        {
            _ocorrenciaService = ocorrenciaService;
            _storageService = storageService;
            _relatorioService = relatorioService;
            _exportacaoService = exportacaoService;
            _logger = logger;
        }

        // ══════════════════════════════════════════════════════════════════════════
        // POST /api/v1/ocorrencias — Etapa 1: Criar
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Cria uma nova ocorrência de Defesa Civil (Etapa 1).
        /// </summary>
        /// <param name="dados">JSON com dados estruturados (cidadão, local, descrição)</param>
        /// <param name="comprovante">Comprovante de residência (obrigatório) → salvo em Documentos/</param>
        /// <param name="fotos">Fotos do local tiradas pelo cidadão (obrigatório) → salvas em Fotos/Fotos_do_Municipe/</param>
        /// <returns>Protocolo gerado e dados da ocorrência criada</returns>
        /// <response code="201">Ocorrência criada com sucesso</response>
        /// <response code="400">Dados inválidos ou ausentes</response>
        /// <response code="503">Sistema temporariamente indisponível (falha no armazenamento)</response>
        // Abertura publica: o cidadao nao tem conta no sistema.
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.AberturaPublica)]
        [HttpPost]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(typeof(ApiResponse<OcorrenciaCriadaDto>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> CriarOcorrencia(
            [FromForm] CriarOcorrenciaUploadDto upload,
            [FromServices] SIG_Defesa_Civil.API.Services.Captcha.DesafioAntiRoboService antiRobo)
        {
            // Anti-robô só na abertura ANÔNIMA. A equipe logada registra pelo balcão
            // na mesma rota e não passa por isso. A mensagem ao cliente é genérica de
            // propósito: o motivo exato vai só para o log.
            if (User.Identity?.IsAuthenticated != true)
            {
                var motivo = !string.IsNullOrEmpty(upload.Site)
                    ? "campo-isca preenchido"
                    : antiRobo.Validar(upload.Desafio, upload.Assinatura, upload.Nonce);
                if (motivo != null)
                {
                    _logger.LogWarning("Abertura pública recusada pelo anti-robô. IP: {IP}, Motivo: {Motivo}",
                        ObterIpCliente(), motivo);
                    return BadRequest(ApiResponse<object>.Error(
                        "Não foi possível confirmar o envio. Recarregue a página e tente de novo.",
                        ErrosRequisicoes.VALIDACAO_FALHOU));
                }
            }

            // Restaure as variáveis para o seu código atual continuar funcionando sem precisar reescrever tudo abaixo:
            var dados = upload.Dados;
            var comprovante = upload.Comprovante;
            var fotos = upload.Fotos;

            var ipOrigem = ObterIpCliente();
            // Endpoint público — cidadãos não têm conta no sistema.
            // O ID do criador é resolvido internamente pelo serviço a partir do CPF informado.


            _logger.LogInformation(
                "Recebida requisição de criação de ocorrência. IP: {IP}, Fotos: {Count}",
                ipOrigem, fotos?.Count ?? 0);

            try
            {
                if (string.IsNullOrWhiteSpace(dados))
                    return BadRequest(ApiResponse<object>.Error(
                        "O campo 'dados' é obrigatório",
                        ErrosRequisicoes.DADOS_AUSENTES));

                CriarOcorrenciaRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<CriarOcorrenciaRequest>(
                        dados,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Erro ao deserializar JSON de dados");
                    return BadRequest(ApiResponse<object>.Error(
                        "Formato JSON inválido no campo 'dados'",
                        ErrosRequisicoes.JSON_INVALIDO));
                }

                if (request == null)
                    return BadRequest(ApiResponse<object>.Error(
                        "Dados da ocorrência inválidos",
                        ErrosRequisicoes.DADOS_INVALIDOS));

                var errosValidacao = ValidarRequest(request);
                if (errosValidacao.Count > 0)
                    return BadRequest(ApiResponse<object>.Error(
                        $"Erros de validação: {string.Join(", ", errosValidacao)}",
                        ErrosRequisicoes.VALIDACAO_FALHOU));

                if (comprovante == null)
                    return BadRequest(ApiResponse<object>.Error(
                        "O comprovante de residência é obrigatório",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                if (fotos == null || fotos.Count == 0)
                    return BadRequest(ApiResponse<object>.Error(
                        "É obrigatório enviar ao menos uma foto do local",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                // Teto de fotos: era ilimitado, e um envio só podia carregar centenas
                // de imagens até esbarrar no limite de 20 MB do nginx.
                if (fotos.Count > ValidadorArquivoUpload.MaximoFotos)
                    return BadRequest(ApiResponse<object>.Error(
                        $"Envie no máximo {ValidadorArquivoUpload.MaximoFotos} fotos por ocorrência.",
                        ErrosRequisicoes.VALIDACAO_FALHOU));

                // Mapeia campos tipados → ArquivoUploadDto com TipoArquivo correto
                request.Arquivos = new List<ArquivoUploadDto>
                {
                    new() { TipoArquivo = TipoArquivo.COMPROVANTE_RESIDENCIA, File = comprovante }
                };
                request.Arquivos.AddRange(fotos.Select(f =>
                    new ArquivoUploadDto { TipoArquivo = TipoArquivo.FOTO_CIDADAO, File = f }));

                // Extensão permitida E conteúdo correspondente. Antes só o tamanho era
                // conferido: a extensão vinha do nome enviado pelo cliente e ia direto
                // para o disco, então o servidor guardava e servia arquivo arbitrário.
                foreach (var arquivo in request.Arquivos)
                {
                    var recusa = await ValidadorArquivoUpload.ValidarAsync(arquivo.File);
                    if (recusa != null)
                    {
                        _logger.LogWarning(
                            "Upload recusado na abertura pública. IP: {IP}, Motivo: {Motivo}",
                            ipOrigem, recusa);

                        return BadRequest(ApiResponse<object>.Error(
                            recusa, ErrosRequisicoes.ARQUIVO_MUITO_GRANDE));
                    }
                }

                var resultado = await _ocorrenciaService.CriarOcorrenciaAsync(request);

                _logger.LogInformation("Ocorrência criada. Protocolo: {Protocolo}", resultado.Protocolo);

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<OcorrenciaCriadaDto>.Success(resultado, "Ocorrência registrada com sucesso"));
            }
            catch (StorageException ex)
            {
                _logger.LogError(ex, "Falha ao salvar arquivos no disco. IP: {IP}, Tipo: {Tipo}", ipOrigem, ex.TipoErro);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Sistema temporariamente indisponível. Tente novamente em alguns minutos.",
                        ErrosRequisicoes.UPLOAD_FAILED));
            }
            catch (InvalidOperationException ex)
            {
                return ErroNegocio(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, "CriarOcorrencia");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias/acompanhar — Consulta pública cidadão
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Consulta pública: cidadão acompanha sua ocorrência via protocolo + CPF.
        /// Retorna dados mascarados (LGPD). Não requer autenticação.
        /// </summary>
        /// <param name="protocolo">Número do protocolo (ex: 2026-0001)</param>
        /// <param name="cpf">
        /// CPF, celular ou telefone fixo do solicitante — o documento é opcional na
        /// abertura, então o telefone também identifica. O nome do parâmetro continua
        /// <c>cpf</c> para não quebrar links já salvos; <c>identificacao</c> é o apelido novo.
        /// </param>
        /// <response code="200">Detalhe mascarado da ocorrência</response>
        /// <response code="400">Protocolo ou identificação não informados</response>
        /// <response code="403">A identificação não corresponde ao solicitante, ou a ocorrência não tem como ser conferida</response>
        /// <response code="404">Protocolo não encontrado</response>
        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias/desafio — anti-robô da abertura pública
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Entrega um desafio de prova de trabalho para o formulário público de
        /// abertura. O navegador o resolve e envia a resposta junto com a ocorrência.
        /// </summary>
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.ConsultaPublica)]
        [HttpGet("desafio")]
        public IActionResult ObterDesafio(
            [FromServices] SIG_Defesa_Civil.API.Services.Captcha.DesafioAntiRoboService antiRobo)
        {
            var (desafio, assinatura, dificuldade) = antiRobo.Emitir();
            return Ok(ApiResponse<object>.Success(new { desafio, assinatura, dificuldade }));
        }

        // Consulta publica: protegida por protocolo + identificacao do solicitante,
        // nao por sessao. Devolve dados mascarados.
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.ConsultaPublica)]
        [HttpGet("acompanhar")]
        [ProducesResponseType(typeof(ApiResponse<OcorrenciaDetalheDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> AcompanharSolicitacao(
            [FromQuery] string protocolo,
            [FromQuery] string? cpf,
            [FromQuery] string? identificacao)
        {
            var informado = !string.IsNullOrWhiteSpace(identificacao) ? identificacao : cpf;

            if (string.IsNullOrWhiteSpace(protocolo) || string.IsNullOrWhiteSpace(informado))
                return BadRequest(ApiResponse<object>.Error(
                    "Informe o protocolo e o CPF ou celular do solicitante",
                    ErrosRequisicoes.DADOS_AUSENTES));

            try
            {
                var resultado = await _ocorrenciaService.AcompanharAsync(
                    protocolo.Trim(), informado.Trim());
                return Ok(ApiResponse<OcorrenciaDetalheDto>.Success(resultado));
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    ApiResponse<object>.Error(ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            // Antes do 404 genérico: não é protocolo inexistente, é protocolo sem como conferir.
            catch (InvalidOperationException ex) when (ex.Message == OcorrenciaService.SEM_COMO_CONFERIR)
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    ApiResponse<object>.Error(ex.Message, ErrosRequisicoes.SEM_COMO_CONFERIR));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"AcompanharSolicitacao(protocolo={protocolo})");
            }
        }

        /// <summary>
        /// Exporta para .xlsx as ocorrências que o filtro atual seleciona.
        /// </summary>
        /// <remarks>
        /// Usa exatamente o mesmo recorte da listagem — os parâmetros são os mesmos —
        /// então o que a tela mostra é o que a planilha traz. <b>Sem dados do
        /// solicitante</b>: o arquivo sai do sistema e perde o controle de acesso.
        /// Teto de 20 mil linhas.
        /// </remarks>
        /// <response code="200">Planilha gerada</response>
        // GET /api/v1/ocorrencias/exportar
        // Destrutivo/exportação: só ADMIN e ATENDENTE. Os dados de produção (12/2026)
        // mostram que são eles que excluem e operam — o vistoriador quase não usa a conta.
        [Authorize(Roles = "ADMIN,ATENDENTE")]
        [HttpGet("exportar")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<IActionResult> Exportar([FromQuery] FiltroOcorrenciaDto filtros)
        {
            try
            {
                var bytes = await _exportacaoService.ExportarAsync(filtros);
                var nome = $"ocorrencias_{DateTime.Now:yyyy-MM-dd_HHmm}.xlsx";

                return File(
                    bytes,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    nome);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, "Exportar");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias — Listar (dados mascarados LGPD)
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Lista ocorrências com dados pessoais mascarados (LGPD).
        /// Suporta filtros por status, grau de risco, emergência, bairro e período.
        /// </summary>
        /// <response code="200">Lista de ocorrências mascaradas</response>
        [HttpGet]
        [ProducesResponseType(typeof(ApiResponse<List<OcorrenciaListagemDto>>), StatusCodes.Status200OK)]
        public async Task<IActionResult> ListarOcorrencias(
            [FromQuery] StatusOcorrencia? status,
            [FromQuery] SituacaoOcorrencia? situacao,
            [FromQuery] GrauRisco? grauRisco,
            [FromQuery] bool? emergencia,
            [FromQuery] string? bairro,
            [FromQuery] string? protocolo,
            [FromQuery] int? vistoriadorId,
            [FromQuery] DateTime? dataInicio,
            [FromQuery] DateTime? dataFim,
            [FromQuery] string? cpfInicio,
            [FromQuery] int pagina = 1,
            [FromQuery] int tamanhoPagina = 50)
        {
            try
            {
                var filtros = new FiltroOcorrenciaDto
                {
                    Status = status,
                    Situacao = situacao,
                    GrauRiscoInicial = grauRisco,
                    Emergencia = emergencia,
                    Bairro = bairro,
                    Protocolo = protocolo,
                    VistoriadorId = vistoriadorId,
                    DataInicio = dataInicio,
                    DataFim = dataFim,
                    CpfInicio = cpfInicio
                };

                var paginacao = new PaginacaoDto
                {
                    PaginaAtual = pagina,
                    ItensPorPagina = Math.Min(tamanhoPagina, 100)
                };

                var resultado = await _ocorrenciaService.ListarOcorrenciasMascaradasAsync(filtros, paginacao);

                return Ok(ApiResponse<List<OcorrenciaListagemDto>>.Success(
                    resultado, $"{resultado.Count} ocorrência(s) encontrada(s)"));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, "ListarOcorrencias");
            }
        }

        /// <summary>
        /// Contagem de ocorrências por status, com os mesmos filtros da listagem.
        /// Alimenta os contadores das abas (Ativas/Histórico) e as colunas do kanban.
        /// </summary>
        /// <response code="200">Totais por status</response>
        [HttpGet("resumo")]
        [ProducesResponseType(typeof(ApiResponse<ResumoOcorrenciasDto>), StatusCodes.Status200OK)]
        public async Task<IActionResult> ObterResumo(
            [FromQuery] StatusOcorrencia? status,
            [FromQuery] SituacaoOcorrencia? situacao,
            [FromQuery] GrauRisco? grauRisco,
            [FromQuery] bool? emergencia,
            [FromQuery] string? bairro,
            [FromQuery] string? protocolo,
            [FromQuery] int? vistoriadorId,
            [FromQuery] DateTime? dataInicio,
            [FromQuery] DateTime? dataFim,
            [FromQuery] string? cpfInicio)
        {
            try
            {
                var filtros = new FiltroOcorrenciaDto
                {
                    Status = status,
                    Situacao = situacao,
                    GrauRiscoInicial = grauRisco,
                    Emergencia = emergencia,
                    Bairro = bairro,
                    Protocolo = protocolo,
                    VistoriadorId = vistoriadorId,
                    DataInicio = dataInicio,
                    DataFim = dataFim,
                    CpfInicio = cpfInicio
                };

                var resultado = await _ocorrenciaService.ObterResumoAsync(filtros);
                return Ok(ApiResponse<ResumoOcorrenciasDto>.Success(resultado));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, "ObterResumo");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias/{id} — Detalhe completo (mascarado)
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Retorna o detalhe completo de uma ocorrência com todas as etapas preenchidas.
        /// Dados do solicitante são mascarados por padrão (LGPD).
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <response code="200">Detalhe completo da ocorrência</response>
        /// <response code="404">Ocorrência não encontrada</response>
        [HttpGet("{id:int}")]
        [ProducesResponseType(typeof(ApiResponse<OcorrenciaDetalheDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ObterDetalhe([FromRoute] int id)
        {
            try
            {
                var resultado = await _ocorrenciaService.ObterDetalhesAsync(id);
                return Ok(ApiResponse<OcorrenciaDetalheDto>.Success(resultado));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ObterDetalhe({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // PUT /api/v1/ocorrencias/{id} — Atualizar dados da Etapa 1
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Atualiza dados da Etapa 1 (cidadão, local, descrição).
        /// Apenas os campos enviados são alterados (semântica PATCH).
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="request">Campos a atualizar</param>
        /// <response code="200">Dados atualizados</response>
        /// <response code="404">Ocorrência não encontrada</response>
        [HttpPut("{id:int}")]
        [ProducesResponseType(typeof(ApiResponse<OcorrenciaCriadaDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> AtualizarOcorrencia(
            [FromRoute] int id,
            [FromBody] AtualizarOcorrenciaRequest request)
        {
            try
            {
                var resultado = await _ocorrenciaService.AtualizarOcorrenciaAsync(id, request, ObterUsuarioIdInterno());
                return Ok(ApiResponse<OcorrenciaCriadaDto>.Success(resultado, "Ocorrência atualizada com sucesso"));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"AtualizarOcorrencia({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // DELETE /api/v1/ocorrencias/{id} — Soft-delete
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Exclui logicamente uma ocorrência (soft-delete).
        /// O registro continua no banco para auditoria; status é alterado para CANCELADA.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="motivo">Motivo opcional da exclusão</param>
        /// <response code="204">Excluída com sucesso</response>
        /// <response code="404">Ocorrência não encontrada</response>
        // Destrutivo/exportação: só ADMIN e ATENDENTE. Os dados de produção (12/2026)
        // mostram que são eles que excluem e operam — o vistoriador quase não usa a conta.
        [Authorize(Roles = "ADMIN,ATENDENTE")]
        [HttpDelete("{id:int}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ExcluirOcorrencia(
            [FromRoute] int id,
            [FromQuery] string? motivo)
        {
            try
            {
                await _ocorrenciaService.ExcluirAsync(id, ObterUsuarioIdInterno(), motivo);
                return NoContent();
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ExcluirOcorrencia({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // POST /api/v1/ocorrencias/{id}/restaurar — Restaurar exclusão
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Restaura uma ocorrência previamente excluída (limpa o soft-delete).
        /// Status retorna para CANCELADA — ajuste manual necessário.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <response code="200">Ocorrência restaurada</response>
        /// <response code="404">Ocorrência não encontrada ou não está excluída</response>
        // Destrutivo/exportação: só ADMIN e ATENDENTE. Os dados de produção (12/2026)
        // mostram que são eles que excluem e operam — o vistoriador quase não usa a conta.
        [Authorize(Roles = "ADMIN,ATENDENTE")]
        [HttpPost("{id:int}/restaurar")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> RestaurarOcorrencia([FromRoute] int id)
        {
            try
            {
                await _ocorrenciaService.RestaurarAsync(id, ObterUsuarioIdInterno());
                return Ok(ApiResponse<object>.Success(null, "Ocorrência restaurada com sucesso"));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"RestaurarOcorrencia({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // POST /api/v1/ocorrencias/{id}/revelar-dados — LGPD
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Revela os dados pessoais não mascarados de uma ocorrência.
        /// LGPD: exige justificativa ≥ 10 caracteres e registra auditoria obrigatória.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="request">Usuário solicitante e justificativa</param>
        /// <response code="200">Dados revelados com registro de auditoria</response>
        /// <response code="403">Usuário sem permissão (CIDADAO não pode revelar)</response>
        /// <response code="404">Ocorrência não encontrada</response>
        [HttpPost("{id:int}/revelar-dados")]
        [ProducesResponseType(typeof(ApiResponse<OcorrenciaDadosSensiveisDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> RevelarDados(
            [FromRoute] int id,
            [FromBody] RevelarDadosRequest request)
        {
            try
            {
                var resultado = await _ocorrenciaService.RevelarDadosSensiveisAsync(
                    id, request, ObterIpCliente(),
                    ObterUsuarioIdInterno(),
                    Request.Headers.UserAgent.FirstOrDefault());
                return Ok(ApiResponse<OcorrenciaDadosSensiveisDto>.Success(resultado));
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    ApiResponse<object>.Error(ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"RevelarDados({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias/{id}/arquivos/download — Download de arquivo
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Faz o download de um arquivo vinculado a uma ocorrência.
        /// O caminho relativo é validado contra a lista de arquivos da ocorrência (segurança).
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="caminho">Caminho relativo do arquivo (ex: /2026-0001/Documentos/FOTO_CIDADAO_uuid.jpg)</param>
        /// <response code="200">Stream do arquivo</response>
        /// <response code="404">Ocorrência ou arquivo não encontrado</response>
        [HttpGet("{id:int}/arquivos/download")]
        [Produces("application/octet-stream", "image/jpeg", "image/png", "application/pdf")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> DownloadArquivo(
            [FromRoute] int id,
            [FromQuery] string caminho)
        {
            try
            {
                var ocorrencia = await _ocorrenciaService.ObterDetalhesAsync(id);

                var arquivoExiste = ocorrencia.Arquivos
                    .Any(a => string.Equals(a.CaminhoRelativo, caminho, StringComparison.OrdinalIgnoreCase));

                if (!arquivoExiste)
                    return NaoEncontrado("Arquivo não encontrado para esta ocorrência.");

                var stream = await _storageService.LerArquivoAsync(caminho);
                var contentType = ObterContentType(caminho);
                var nomeArquivo = Path.GetFileName(caminho);

                return File(stream, contentType, nomeArquivo);
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (FileNotFoundException)
            {
                return NaoEncontrado("Arquivo não encontrado no armazenamento.");
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"DownloadArquivo({id}, {caminho})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // GET /api/v1/ocorrencias/{id}/arquivos — Central de Documentos
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Lista os arquivos de uma ocorrência para exibição na Central de Documentos.
        /// Suporta filtro por categoria via <paramref name="tipoArquivo"/> para lazy loading
        /// por categoria no frontend (omitir para retornar todos os arquivos de uma vez).
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="tipoArquivo">
        /// Filtro por categoria (string enum).
        /// Valores aceitos: FOTO_CIDADAO | COMPROVANTE_RESIDENCIA | FICHA_VISTORIA | FOTO_CAMPO | RELATORIO_FINAL
        /// </param>
        /// <response code="200">Lista de arquivos da ocorrência</response>
        /// <response code="404">Ocorrência não encontrada</response>
        [HttpGet("{id:int}/arquivos")]
        [ProducesResponseType(typeof(ApiResponse<List<ArquivoListagemDto>>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ListarArquivos(
            [FromRoute] int id,
            [FromQuery] string? tipoArquivo)
        {
            try
            {
                var resultado = await _ocorrenciaService.ListarArquivosAsync(id, tipoArquivo);
                return Ok(ApiResponse<List<ArquivoListagemDto>>.Success(
                    resultado,
                    $"{resultado.Count} arquivo(s) encontrado(s)"));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ListarArquivos({id}, {tipoArquivo})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // Central de Documentos — pastas e upload
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Lista as pastas da ocorrência na Central de Documentos
        /// (padrão + personalizadas criadas pelo usuário).
        /// </summary>
        [HttpGet("{id:int}/arquivos/pastas")]
        [ProducesResponseType(typeof(ApiResponse<List<string>>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ListarPastas([FromRoute] int id)
        {
            try
            {
                var resultado = await _ocorrenciaService.ListarPastasAsync(id);
                return Ok(ApiResponse<List<string>>.Success(resultado));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ListarPastas({id})");
            }
        }

        /// <summary>
        /// Cria uma pasta personalizada para a ocorrência (ex.: "Retorno").
        /// </summary>
        /// <response code="201">Pasta criada; retorna a lista atualizada de pastas</response>
        [HttpPost("{id:int}/arquivos/pastas")]
        [ProducesResponseType(typeof(ApiResponse<List<string>>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> CriarPasta(
            [FromRoute] int id,
            [FromBody] CriarPastaRequest request)
        {
            try
            {
                var resultado = await _ocorrenciaService.CriarPastaAsync(
                    id, request.Nome, ObterUsuarioIdInterno());
                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<List<string>>.Success(resultado, "Pasta criada com sucesso"));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return ErroNegocio(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"CriarPasta({id})");
            }
        }

        /// <summary>
        /// Adiciona arquivos a uma pasta da Central de Documentos
        /// (fotos, fichas de vistoria, relatórios ou pastas personalizadas).
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="pasta">Nome da pasta de destino (padrão ou personalizada)</param>
        /// <param name="arquivos">Arquivos a enviar (máx. 10 MB cada)</param>
        /// <response code="201">Arquivos adicionados</response>
        [HttpPost("{id:int}/arquivos")]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> AdicionarArquivos(
            [FromRoute] int id,
            [FromForm] string pasta,
            [FromForm] List<IFormFile>? arquivos)
        {
            try
            {
                if (arquivos == null || arquivos.Count == 0)
                    return BadRequest(ApiResponse<object>.Error(
                        "É obrigatório enviar ao menos um arquivo",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                const long maxFileSize = 10 * 1024 * 1024;
                var grande = arquivos.FirstOrDefault(a => a.Length > maxFileSize);
                if (grande != null)
                    return BadRequest(ApiResponse<object>.Error(
                        $"Arquivo '{grande.FileName}' excede o tamanho máximo de 10MB",
                        ErrosRequisicoes.ARQUIVO_MUITO_GRANDE));

                var total = await _ocorrenciaService.AdicionarArquivosAsync(
                    id, pasta, arquivos, ObterUsuarioIdInterno());

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<object>.Success(null, $"{total} arquivo(s) adicionados com sucesso"));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return ErroNegocio(ex.Message);
            }
            catch (StorageException ex)
            {
                _logger.LogError(ex, "Falha ao salvar arquivos da Central. Ocorrência: {Id}", id);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Sistema temporariamente indisponível. Tente novamente em alguns minutos.",
                        ErrosRequisicoes.UPLOAD_FAILED));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"AdicionarArquivos({id}, {pasta})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // Retorno do relatório assinado (PDF) e acompanhamento do cidadão
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Recebe o relatório final preenchido e assinado em PDF (etapa de retorno
        /// do relatório). Substitui o PDF anterior se já existir.
        /// </summary>
        /// <response code="201">Relatório assinado salvo</response>
        [HttpPost("{id:int}/relatorio-assinado")]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> SalvarRelatorioAssinado(
            [FromRoute] int id,
            [FromForm] List<IFormFile>? arquivos)
        {
            var arquivo = arquivos?.FirstOrDefault();
            try
            {
                if (arquivo == null || arquivo.Length == 0)
                    return BadRequest(ApiResponse<object>.Error(
                        "Envie o relatório assinado em PDF",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                if (!arquivo.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    return BadRequest(ApiResponse<object>.Error(
                        "O relatório assinado deve ser um arquivo PDF",
                        ErrosRequisicoes.DADOS_INVALIDOS));

                const long maxFileSize = 10 * 1024 * 1024;
                if (arquivo.Length > maxFileSize)
                    return BadRequest(ApiResponse<object>.Error(
                        "O PDF excede o tamanho máximo de 10MB",
                        ErrosRequisicoes.ARQUIVO_MUITO_GRANDE));

                await _ocorrenciaService.SalvarRelatorioAssinadoAsync(
                    id, arquivo, ObterUsuarioIdInterno());

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<object>.Success(null, "Relatório assinado salvo com sucesso"));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"SalvarRelatorioAssinado({id})");
            }
        }

        /// <summary>
        /// Download do relatório final para o cidadão (acompanhamento por protocolo + CPF).
        /// Prefere o PDF assinado; sem ele, retorna o relatório gerado.
        /// </summary>
        /// <response code="200">Arquivo do relatório</response>
        /// <response code="404">Relatório ainda não disponível</response>
        // Idem: mesma conferencia de protocolo + identificacao.
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.ConsultaPublica)]
        [HttpGet("acompanhar/relatorio")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> BaixarRelatorioAcompanhamento(
            [FromQuery] string protocolo,
            [FromQuery] string? cpf,
            [FromQuery] string? identificacao)
        {
            var informado = !string.IsNullOrWhiteSpace(identificacao) ? identificacao : cpf;

            if (string.IsNullOrWhiteSpace(protocolo) || string.IsNullOrWhiteSpace(informado))
                return BadRequest(ApiResponse<object>.Error(
                    "Informe o protocolo e o CPF ou celular do solicitante",
                    ErrosRequisicoes.DADOS_AUSENTES));

            try
            {
                var resultado = await _ocorrenciaService.ObterRelatorioAcompanhamentoAsync(
                    protocolo, informado);

                if (resultado == null)
                    return NaoEncontrado("O relatório final ainda não está disponível para esta ocorrência.");

                var (conteudo, nome, contentType) = resultado.Value;
                return File(conteudo, contentType, nome);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    ApiResponse<object>.Error(ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            catch (InvalidOperationException ex) when (ex.Message == OcorrenciaService.SEM_COMO_CONFERIR)
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    ApiResponse<object>.Error(ex.Message, ErrosRequisicoes.SEM_COMO_CONFERIR));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"BaixarRelatorioAcompanhamento({protocolo})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // RASCUNHO DA VISTORIA — GET / PUT / DELETE
        // /api/v1/ocorrencias/{id}/rascunho-vistoria
        //
        // O formulário de campo é longo e o aplicativo pode ser recarregado no meio.
        // O rascunho guarda o preenchimento sem criar vistoria nem mexer no status.
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>Rascunho da vistoria do usuário logado para esta ocorrência.</summary>
        /// <response code="200">Rascunho encontrado</response>
        /// <response code="204">Não há rascunho</response>
        [HttpGet("{id:int}/rascunho-vistoria")]
        [ProducesResponseType(typeof(ApiResponse<RascunhoVistoriaDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<IActionResult> ObterRascunhoVistoria([FromRoute] int id)
        {
            try
            {
                var rascunho = await _ocorrenciaService.ObterRascunhoVistoriaAsync(
                    id, ObterUsuarioIdInterno());

                return rascunho == null
                    ? NoContent()
                    : Ok(ApiResponse<RascunhoVistoriaDto>.Success(rascunho));
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(ApiResponse<object>.Error(
                    ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ObterRascunhoVistoria({id})");
            }
        }

        /// <summary>Salva o preenchimento em andamento. Substitui o rascunho anterior.</summary>
        /// <response code="200">Rascunho salvo</response>
        /// <response code="404">Ocorrência não encontrada</response>
        [HttpPut("{id:int}/rascunho-vistoria")]
        [ProducesResponseType(typeof(ApiResponse<RascunhoVistoriaDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> SalvarRascunhoVistoria(
            [FromRoute] int id,
            [FromBody] SalvarRascunhoVistoriaRequest request)
        {
            try
            {
                var rascunho = await _ocorrenciaService.SalvarRascunhoVistoriaAsync(
                    id, ObterUsuarioIdInterno(), request.ConteudoJson);

                return Ok(ApiResponse<RascunhoVistoriaDto>.Success(
                    rascunho, "Rascunho salvo."));
            }
            catch (InvalidOperationException ex)
            {
                return NaoEncontrado(ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(ApiResponse<object>.Error(
                    ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"SalvarRascunhoVistoria({id})");
            }
        }

        /// <summary>Descarta o rascunho do usuário logado.</summary>
        /// <response code="204">Descartado (ou já não existia)</response>
        [HttpDelete("{id:int}/rascunho-vistoria")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<IActionResult> DescartarRascunhoVistoria([FromRoute] int id)
        {
            try
            {
                await _ocorrenciaService.DescartarRascunhoVistoriaAsync(
                    id, ObterUsuarioIdInterno());
                return NoContent();
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(ApiResponse<object>.Error(
                    ex.Message, ErrosRequisicoes.ACESSO_NEGADO));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"DescartarRascunhoVistoria({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // POST /api/v1/ocorrencias/{id}/assinatura/{vistoriaId} — Assinatura do Munícipe
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Salva a assinatura digital do munícipe coletada via canvas no app.
        /// Substitui assinatura anterior caso já exista.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="vistoriaId">ID da vistoria à qual a assinatura pertence</param>
        /// <param name="arquivos">Imagem PNG da assinatura (max 2 MB)</param>
        /// <response code="201">Assinatura salva com sucesso</response>
        /// <response code="400">Arquivo ausente ou muito grande</response>
        /// <response code="404">Ocorrência ou vistoria não encontrada</response>
        /// <response code="503">Falha no armazenamento</response>
        [HttpPost("{id:int}/assinatura/{vistoriaId:int}")]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> SalvarAssinatura(
            [FromRoute] int id,
            [FromRoute] int vistoriaId,
            [FromForm] List<IFormFile>? arquivos)
        {
            var arquivo = arquivos?.FirstOrDefault();

            try
            {
                if (arquivo == null || arquivo.Length == 0)
                    return BadRequest(ApiResponse<object>.Error(
                        "Nenhuma assinatura enviada.",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                const long maxSize = 2 * 1024 * 1024; // 2 MB
                if (arquivo.Length > maxSize)
                    return BadRequest(ApiResponse<object>.Error(
                        "Arquivo de assinatura excede o tamanho máximo de 2 MB.",
                        ErrosRequisicoes.ARQUIVO_MUITO_GRANDE));

                await _ocorrenciaService.SalvarAssinaturaAsync(id, vistoriaId, arquivo, ObterUsuarioIdInterno());

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<object>.Success(null, "Assinatura do munícipe salva com sucesso."));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (StorageException ex)
            {
                _logger.LogError(ex, "Falha ao salvar assinatura para ocorrência {Id}", id);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Sistema temporariamente indisponível. Tente novamente em alguns minutos.",
                        ErrosRequisicoes.UPLOAD_FAILED));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"SalvarAssinatura({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // POST /api/v1/ocorrencias/{id}/assinatura-vistoriador/{vistoriaId}/{vistoriadorId}
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Salva a assinatura de um vistoriador da equipe que conduziu a vistoria.
        /// Cada vistoriador designado tem a sua assinatura; reassinar substitui a dele.
        /// Pode ser coletada depois de a vistoria estar registrada.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="vistoriaId">ID da vistoria</param>
        /// <param name="vistoriadorId">ID do vistoriador que está assinando</param>
        /// <param name="arquivos">Imagem PNG da assinatura (max 2 MB)</param>
        /// <response code="201">Assinatura salva com sucesso</response>
        /// <response code="400">Arquivo ausente, muito grande ou vistoriador fora da equipe</response>
        /// <response code="404">Ocorrência ou vistoria não encontrada</response>
        /// <response code="503">Falha no armazenamento</response>
        [HttpPost("{id:int}/assinatura-vistoriador/{vistoriaId:int}/{vistoriadorId:int}")]
        [Consumes("multipart/form-data")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> SalvarAssinaturaVistoriador(
            [FromRoute] int id,
            [FromRoute] int vistoriaId,
            [FromRoute] int vistoriadorId,
            [FromForm] List<IFormFile>? arquivos)
        {
            var arquivo = arquivos?.FirstOrDefault();

            try
            {
                if (arquivo == null || arquivo.Length == 0)
                    return BadRequest(ApiResponse<object>.Error(
                        "Nenhuma assinatura enviada.",
                        ErrosRequisicoes.ARQUIVOS_AUSENTES));

                const long maxSize = 2 * 1024 * 1024; // 2 MB
                if (arquivo.Length > maxSize)
                    return BadRequest(ApiResponse<object>.Error(
                        "Arquivo de assinatura excede o tamanho máximo de 2 MB.",
                        ErrosRequisicoes.ARQUIVO_MUITO_GRANDE));

                await _ocorrenciaService.SalvarAssinaturaVistoriadorAsync(
                    id, vistoriaId, vistoriadorId, arquivo, ObterUsuarioIdInterno());

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<object>.Success(null, "Assinatura do vistoriador salva com sucesso."));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                // Vistoriador fora da equipe da vistoria
                return BadRequest(ApiResponse<object>.Error(
                    ex.Message, ErrosRequisicoes.VALIDACAO_FALHOU));
            }
            catch (StorageException ex)
            {
                _logger.LogError(ex,
                    "Falha de armazenamento ao salvar assinatura do vistoriador {VistoriadorId}", vistoriadorId);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Sistema temporariamente indisponível. Tente novamente em alguns minutos.",
                        ErrosRequisicoes.UPLOAD_FAILED));
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"SalvarAssinaturaVistoriador({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // RELATÓRIO FINAL — POST + DELETE /api/v1/ocorrencias/{id}/relatorio
        // Uma ocorrência → um relatório final. Pode ser excluído e regerado.
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Gera o relatório final da ocorrência preenchendo o template .docx com os dados
        /// da vistoria selecionada. Se já existir um relatório, ele é substituído.
        /// O arquivo gerado fica em [Protocolo]/Documentos/relatorio_final_{id}.docx.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <param name="request">ID da vistoria a ser usada para o preenchimento</param>
        /// <response code="201">Relatório gerado com sucesso</response>
        /// <response code="404">Ocorrência ou vistoria não encontrada</response>
        /// <response code="422">Dados insuficientes para gerar o relatório</response>
        /// <response code="503">Falha ao gerar ou salvar o arquivo</response>
        // POST /api/v1/ocorrencias/{id}/relatorio
        [HttpPost("{id:int}/relatorio")]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status201Created)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> GerarRelatorio(
            [FromRoute] int id,
            [FromBody] GerarRelatorioRequest request)
        {
            try
            {
                await _relatorioService.GerarRelatorioAsync(
                    id, request.VistoriaId, ObterUsuarioIdInterno());

                return StatusCode(
                    StatusCodes.Status201Created,
                    ApiResponse<object>.Success(null, "Relatório final gerado com sucesso."));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return ErroNegocio(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao gerar relatório final para ocorrência {Id}", id);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Erro ao gerar o relatório. Verifique o template e tente novamente.",
                        ErrosRequisicoes.ERRO_INTERNO));
            }
        }

        /// <summary>
        /// Baixa a ficha de vistoria (o "Registro de Ocorrência" oficial) já preenchida
        /// com o que se sabe da ocorrência até agora, para imprimir e levar a campo.
        /// </summary>
        /// <remarks>
        /// Disponível em <b>qualquer fase</b>: o que ainda não existe sai em branco.
        /// Nada é gravado — o arquivo é montado na hora e devolvido direto, sem ocupar
        /// a Central de Documentos nem a tabela de arquivos.
        /// </remarks>
        /// <param name="id">ID da ocorrência</param>
        /// <response code="200">Ficha gerada</response>
        /// <response code="404">Ocorrência não encontrada</response>
        /// <response code="503">Template ausente ou falha ao montar o arquivo</response>
        // GET /api/v1/ocorrencias/{id}/ficha-vistoria
        [HttpGet("{id:int}/ficha-vistoria")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
        public async Task<IActionResult> BaixarFichaVistoria([FromRoute] int id)
        {
            try
            {
                var bytes = await _relatorioService.GerarFichaVistoriaAsync(id);

                return File(
                    bytes,
                    "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    $"ficha_vistoria_{id}.docx");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrada"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao gerar a ficha de vistoria da ocorrência {Id}", id);
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    ApiResponse<object>.Error(
                        "Erro ao montar a ficha. Verifique o template e tente novamente.",
                        ErrosRequisicoes.ERRO_INTERNO));
            }
        }

        /// <summary>
        /// Remove o registro do relatório final da ocorrência, permitindo que um novo seja gerado.
        /// O arquivo físico permanece no storage como backup.
        /// </summary>
        /// <param name="id">ID da ocorrência</param>
        /// <response code="204">Relatório removido</response>
        /// <response code="404">Nenhum relatório encontrado para esta ocorrência</response>
        // DELETE /api/v1/ocorrencias/{id}/relatorio
        // Destrutivo/exportação: só ADMIN e ATENDENTE. Os dados de produção (12/2026)
        // mostram que são eles que excluem e operam — o vistoriador quase não usa a conta.
        [Authorize(Roles = "ADMIN,ATENDENTE")]
        [HttpDelete("{id:int}/relatorio")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ExcluirRelatorio([FromRoute] int id)
        {
            try
            {
                await _relatorioService.ExcluirRelatorioAsync(id);
                return NoContent();
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("não encontrado"))
            {
                return NaoEncontrado(ex.Message);
            }
            catch (Exception ex)
            {
                return ErroInterno(ex, _logger, $"ExcluirRelatorio({id})");
            }
        }

        // ══════════════════════════════════════════════════════════════════════════
        // HELPERS PRIVADOS
        // ══════════════════════════════════════════════════════════════════════════

        private static List<string> ValidarRequest(CriarOcorrenciaRequest request)
        {
            var erros = new List<string>();

            // Obrigatórios da abertura: nome, telefone de contato e o endereço
            // (sem CEP). Todo o resto é opcional — o atendimento muitas vezes começa
            // com o pouco que o solicitante sabe informar por telefone.
            if (string.IsNullOrWhiteSpace(request.Cidadao?.Nome))
                erros.Add("Nome do cidadão é obrigatório");

            if (string.IsNullOrWhiteSpace(request.Cidadao?.Celular))
                erros.Add("Telefone de contato do cidadão é obrigatório");

            // CPF e e-mail são opcionais: boa parte dos atendimentos chega por
            // telefone ou balcão, sem o documento em mãos. Quando vêm preenchidos,
            // o formato ainda é cobrado.
            if (!string.IsNullOrWhiteSpace(request.Cidadao?.Cpf)
                && (request.Cidadao.Cpf.Length != 11 || !request.Cidadao.Cpf.All(char.IsDigit)))
                erros.Add("CPF deve conter 11 dígitos numéricos");

            if (string.IsNullOrWhiteSpace(request.Local?.Endereco))
                erros.Add("Endereço é obrigatório");

            if (string.IsNullOrWhiteSpace(request.Local?.Bairro))
                erros.Add("Bairro é obrigatório");

            if (string.IsNullOrWhiteSpace(request.Local?.Cidade))
                erros.Add("Cidade é obrigatória");

            if (string.IsNullOrWhiteSpace(request.Local?.Uf) || request.Local.Uf.Length != 2)
                erros.Add("UF é obrigatória (2 caracteres)");

            // A equipe chega no local pelo ponto de referência: numeração costuma
            // faltar nas áreas de risco, e sem referência a visita se perde.
            if (string.IsNullOrWhiteSpace(request.Local?.Referencia))
                erros.Add("Ponto de referência é obrigatório");

            // Teto de tamanho. A abertura é pública: sem isto, cada requisição pode
            // gravar megabytes de texto até o limite de 20 MB do nginx, o que enche
            // o banco e estoura a exportação em Excel e a geração do relatório.
            // Os limites espelham os HasMaxLength do DefesaCivilContext.
            void LimitarTexto(string? valor, int maximo, string rotulo)
            {
                if (!string.IsNullOrEmpty(valor) && valor.Length > maximo)
                    erros.Add($"{rotulo} excede o limite de {maximo} caracteres");
            }

            LimitarTexto(request.DescricaoProblema, 2000, "Descrição do problema");
            LimitarTexto(request.Cidadao?.Nome, 200, "Nome do cidadão");
            LimitarTexto(request.Cidadao?.Email, 200, "E-mail");
            LimitarTexto(request.Cidadao?.Celular, 50, "Celular");
            LimitarTexto(request.Cidadao?.Telefone, 50, "Telefone");
            LimitarTexto(request.Local?.Endereco, 200, "Endereço");
            LimitarTexto(request.Local?.Bairro, 100, "Bairro");
            LimitarTexto(request.Local?.Cidade, 100, "Cidade");
            LimitarTexto(request.Local?.Complemento, 100, "Complemento");
            LimitarTexto(request.Local?.Referencia, 500, "Ponto de referência");

            return erros;
        }

        private static string ObterContentType(string caminho)
        {
            var ext = Path.GetExtension(caminho).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".pdf" => "application/pdf",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                _ => "application/octet-stream",
            };
        }
    }
}
